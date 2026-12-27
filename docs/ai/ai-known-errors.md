# AI Known Errors and Prevention Checklist

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-06-04
**Last Updated:** 2026-11-14

This file tracks repeated AI-agent mistakes so future agents can avoid introducing the same failures.

## How to use this file

1. Review this file before coding.
2. If your task intersects an item below, run its prevention checklist.
3. Add a new entry whenever an AI-caused issue is found and fixed.

## Known-error intake

AI regressions should be recorded here when they are found and fixed:

1. Open an issue and apply the label `ai-known-error`.
2. Include these headings in the issue body so automation can extract fields:
   - `## Area`
   - `## Symptoms`
   - `## Root cause`
   - `## Prevention checklist`
   - `## Verification commands`
3. Add or update an entry in this file during the fix, or use the local docs automation scripts if
   an intake helper is reintroduced.

The former GitHub Actions intake job is archived with the legacy workflow set. Do not assume a
label alone will update this file.

## Entry template

- **ID**: AI-YYYYMMDD-<short-tag>
- **Area**: (docs/build/tests/runtime/config)
- **Symptoms**: What failed.
- **Root cause**: Why the error was introduced.
- **Prevention checklist**: (1) Check 1. (2) Check 2. — *all substance on this one line; see the parser note below*
  - [ ] Check 1, expanded for human readers
  - [ ] Check 2, expanded for human readers
- **Verification commands**: `command-1`; then `command-2`. — *one line, as above*
  - `command` with commentary for human readers
- **Source issue**: #123
- **Status**: open | mitigated | fixed | closed

> **Put every field's substance on the `- **Field**:` line itself.** `load_known_errors`
> (`build/scripts/ai-repo-updater.py:1141-1150`) matches `- \*\*(\w[\w\s]*)\*\*:\s*(.*)` per line and
> keeps only that line's remainder; indented continuation lines never match and are dropped. So a
> checklist written only as an indented list reaches `python3 build/scripts/ai-repo-updater.py
> known-errors` as an **empty string**, and a field line holding just a lead-in sentence is truncated
> to that fragment. Every entry predating this note has that shape and loads empty. Indented detail is
> still welcome for human readers — but it is invisible to the agents this file exists to serve, so it
> must repeat rather than replace what the field line says. Verify with the `known-errors` command
> above after adding an entry.

> **Status is checked.** Each `### AI-` entry needs exactly one `- **Status**:` line whose value is
> exactly `open`, `mitigated`, `fixed`, or `closed`, with nothing after it; put detail in a separate
> `- **Fixed in**:` line. `python3 build/scripts/docs/check-ai-inventory.py --summary` reports any
> other value as `known-error-status` drift and exits non-zero.

---

## Known issues

### AI-20261118-unbound-ledger-transitional
- **Area**: runtime/accounting/ledger
- **Symptoms**: A new posting path accepts an invented account (for example `new LedgerAccount("Plug", Asset)`) or posts lines with no currency, and nothing fails until a report or reconciliation disagrees.
- **Root cause**: `new Ledger()` creates an unbound ledger that accepts any account and currency-less lines for legacy fund, partnership, consolidation, lending and workbench callers.
- **Prevention checklist**: (1) Create new posting ledgers with `new Ledger(LedgerPolicy.Trading(currency))` or another `LedgerPolicy`. (2) Resolve every account through `IChartOfAccounts.Resolve`; add a `LedgerAccountRole` instead of constructing a `LedgerAccount`. (3) When building `LedgerEntry` lines directly for a bound ledger, pass `ledger.Policy.FunctionalAmount(debit, credit)` as the currency. (4) Do not add constructor-time balance checks to `JournalEntry`: reporting builds deliberately partial journal slices.
- **Verification commands**: `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --filter "FullyQualifiedName~LedgerPolicyStrictnessTests|FullyQualifiedName~FileLedgerJournalLogTests"`.
- **Source issue**: Durable, strictly validated ledger work; no external issue created.
- **Status**: mitigated

### AI-20261114-configured-loan-policy-pin
- **Area**: runtime/accounting/direct-lending
- **Symptoms**: Configured loan journals used a global default policy instead of the selected book's custom policy and were rejected by the authoritative book guard.
- **Root cause**: The configured chart/book path was added after an existing unscoped Primary policy lookup, leaving two different sources of posting authority.
- **Prevention checklist**: (1) Resolve configured book, accounting basis and exact policy ID/version together before projection. (2) Use the retained fund/node scope. (3) Test a custom scoped v7 policy against a competing later default v8. (4) Keep legacy unconfigured selection separate and preserve append guards.
- **Verification commands**: `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -p:EnableWindowsTargeting=true --filter FullyQualifiedName~ConfiguredLoanProjection_UsesPinnedChartRetainedOwnerAndExactCustomBookPolicy`.
- **Source issue**: Local integration review and synthetic configured-book regression; no external issue created.
- **Status**: mitigated

### AI-20261114-canonical-fill-lineage
- **Area**: runtime/accounting/Execution
- **Symptoms**: Real PostgreSQL canonical fill workflows rejected acquisition journals with missing Security Master provenance and later rejected sales with incorrectly instrument-scoped gain accounts, although in-memory tests passed.
- **Root cause**: The new producer supplied typed security and lot references but omitted the durable journal boundary's separate lineage metadata and native account identity conventions. A reporting fixture also reused a generic mapping that was not tied to its resolved instrument.
- **Prevention checklist**: (1) Trace every producer through the actual append guards, including metadata, evidence and exact account identities. (2) Derive lineage from the resolved security and book-position versions. (3) Validate supported chart mappings before execution. (4) Run real PostgreSQL acquisition, disposal and fee workflows; use valid instrument-bound lineage in negative fixtures so they reach the intended guard. (5) Preserve existing append validation.
- **Verification commands**: With a synthetic `MERIDIAN_LEDGER_CONNECTION_STRING`, run `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -p:EnableWindowsTargeting=true --filter "FullyQualifiedName~SyntheticFillWorkflow|FullyQualifiedName~SyntheticAccountingWorkflow|FullyQualifiedName~ReportingOpenPositions"`.
- **Source issue**: Local regression reproduced by the named PostgreSQL tests during the scoped accounting integration implementation; no external issue created.
- **Status**: mitigated

### AI-20260205-missing-error-memory
- **Area**: process/documentation
- **Symptoms**: Agents repeatedly reintroduced previously fixed mistakes because no persistent error memory existed.
- **Root cause**: No standardized location documenting recurrent AI errors and prevention steps.
- **Prevention checklist**:
  - [ ] Read this file at task start.
  - [ ] Cross-check your plan against existing known issues.
  - [ ] If a new AI-caused issue is fixed, add/update an entry before PR.
- **Verification commands**:
  - `test -f docs/ai/ai-known-errors.md`
  - `rg "AI-" docs/ai/ai-known-errors.md`
- **Source issue**: manual bootstrap
- **Status**: mitigated

### AI-20260205-wpf-grid-padding
- **Area**: build/WPF/XAML
- **Symptoms**: WPF builds fail with error MC3072: "The property 'Padding' does not exist in XML namespace". Build succeeds in UWP but fails in WPF.
- **Root cause**: Grid control doesn't support Padding property in WPF (unlike UWP/WinUI). This is a WPF/UWP API compatibility difference that agents may not be aware of when porting XAML code.
- **Prevention checklist**:
  - [ ] When working with WPF XAML, check that Grid elements don't use Padding, CornerRadius, BorderBrush, or BorderThickness properties
  - [ ] If padding is needed on a Grid in WPF, wrap it in a Border element instead
  - [ ] Search for `<Grid.*Padding=` pattern in WPF .xaml files before committing
  - [ ] Remember: Border, StackPanel, and DockPanel support Padding in WPF, but Grid does not
- **Verification commands**:
  - `grep -rn '<Grid.*Padding=' src/Meridian.Wpf --include="*.xaml"`
  - `dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release --no-restore -p:TargetFramework=net10.0-windows`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21707017569/job/62600607213
- **Status**: fixed

### AI-20260205-nu1008-central-package-management
- **Area**: build/NuGet/CPM
- **Symptoms**: Build fails with error NU1008: "Projects that use central package version management should not define the version on the PackageReference items but on the PackageVersion items: <PackageName>". This occurs during `dotnet restore` or `dotnet build`.
- **Root cause**: The repository uses Central Package Management (CPM) with `<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>` in `Directory.Packages.props`. When a new package is added to a project's `.csproj` file without adding its version to `Directory.Packages.props`, NuGet restore fails with NU1008.
- **Prevention checklist**:
  - [ ] When adding a new `<PackageReference>` to any `.csproj` or `.fsproj` file, NEVER include a `Version` attribute
  - [ ] Always add the package version to `Directory.Packages.props` using `<PackageVersion Include="PackageName" Version="x.y.z" />`
  - [ ] Search for the appropriate section label in `Directory.Packages.props` (e.g., "Storage", "Testing", "WinUI / Desktop")
  - [ ] After adding package references, run `dotnet restore` to verify no NU1008 errors
  - [ ] Check existing packages in `Directory.Packages.props` for version compatibility before adding new ones
- **Verification commands**:
  - `dotnet restore Meridian.sln /p:EnableWindowsTargeting=true`
  - `dotnet build Meridian.sln -c Release --no-restore /p:EnableWindowsTargeting=true`
  - `grep -r 'PackageReference Include=".*" Version=' --include="*.csproj" --include="*.fsproj" src/ | grep -v '<!--'` (should return no results)
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21707148084/job/62601061503
- **Status**: fixed

### AI-20260206-provider-sdk-cross-file-type-resolution
- **Area**: build/ProviderSdk
- **Symptoms**: Build fails with CS0246 errors in `IProviderMetadata.cs`: "The type or namespace name 'ProviderType' could not be found" and "The type or namespace name 'Backfill' could not be found", even though the types exist in the same project and namespace.
- **Root cause**: When `IProviderMetadata.cs` was moved from the main Meridian project to the ProviderSdk project, it lost access to `ProviderType` (previously in `ProviderRegistry.cs`) and `HistoricalDataCapabilities` (previously in `IHistoricalDataProvider.cs`). A prior fix moved those types into standalone files in ProviderSdk but the cross-file namespace resolution for the relative `Backfill.HistoricalDataCapabilities` reference failed. The fix is to co-locate the `ProviderType` enum in the same file as its consumer and use an explicit `using` directive for the Backfill namespace.
- **Prevention checklist**:
  - [ ] When moving types between projects, verify all type references in the destination project resolve correctly
  - [ ] Use explicit `using` directives for sibling namespaces instead of relative namespace prefixes (e.g., `using X.Y.Backfill;` + `HistoricalDataCapabilities` instead of `Backfill.HistoricalDataCapabilities`)
  - [ ] Co-locate small types (enums, records) with their primary consumer when they are tightly coupled
  - [ ] After moving types, build the specific project in isolation: `dotnet build src/Meridian.ProviderSdk`
- **Verification commands**:
  - `dotnet build src/Meridian.ProviderSdk/Meridian.ProviderSdk.csproj -c Release`
  - `dotnet build Meridian.sln -c Release --no-restore /p:EnableWindowsTargeting=true`
- **Source issue**: PR #860 (incomplete fix)
- **Status**: fixed

### AI-20260207-storage-namespace-circular-dependency
- **Area**: build/Infrastructure
- **Symptoms**: Build fails with CS0234: "The type or namespace name 'Storage' does not exist in the namespace 'Meridian'" in `DataGapRepair.cs`. Three errors on the `using Meridian.Storage` lines.
- **Root cause**: During the layer assembly split (commit `ac7bd35`), `DataGapRepair.cs` was placed in the Infrastructure project but retained `using` statements for `Meridian.Storage`. The Infrastructure project does not (and should not) reference the Storage project to avoid circular dependencies. A prior fix only commented out the lines rather than removing them.
- **Prevention checklist**:
  - [ ] When splitting code into separate assemblies, verify all `using` directives resolve against the project's actual references
  - [ ] Infrastructure layer must never reference Storage layer directly; use abstractions (e.g., `IStorageSink`) injected via DI
  - [ ] Remove dead commented-out code entirely rather than leaving `// using` statements that obscure the issue
  - [ ] After moving files between projects, build the specific project: `dotnet build src/Meridian.Infrastructure`
- **Verification commands**:
  - `dotnet build src/Meridian.Infrastructure/Meridian.Infrastructure.csproj -c Release`
  - `grep -rn 'Meridian\.Storage' src/Meridian.Infrastructure --include="*.cs"` (should return no results)
- **Source issue**: CI build failure on main branch
- **Status**: fixed

### AI-20260210-cs0738-type-collision
- **Area**: build/namespaces
- **Symptoms**: Build fails with error CS0738: "'ConfigService' does not implement interface member 'IConfigService.ValidateConfigAsync(CancellationToken)' because it does not have the matching return type of 'Task<ConfigValidationResult>'". The interface method clearly returns `Task<ConfigValidationResult>` and the implementation returns the same type, yet the compiler rejects it.
- **Root cause**: Two classes with the same name (`ConfigValidationResult`) existed in parent and child namespaces: `Meridian.Ui.Services.ConfigValidationResult` (in DiagnosticsService.cs, removed 2026-12-25) and `Meridian.Ui.Services.Contracts.ConfigValidationResult` (in IConfigService.cs). When `ConfigService` (in the parent namespace) implements `IConfigService`, the compiler cannot disambiguate which `ConfigValidationResult` to use, even though the interface requires the one from the child namespace.
- **Prevention checklist**:
  - [ ] When creating new types, search for existing types with the same name in both parent and child namespaces
  - [ ] Use fully qualified type names in return types when ambiguity is possible: `Task<Contracts.ConfigValidationResult>`
  - [ ] When naming collision is detected, rename the type in the parent namespace with a descriptive prefix (e.g., `DiagnosticConfigValidationResult`)
  - [ ] After refactoring, verify no CS0738 errors: `dotnet build src/Meridian.Ui.Services -c Release`
  - [ ] Check for similar patterns: `grep -rn "class ConfigValidationResult" src --include="*.cs"` should show only one result per type
- **Verification commands**:
  - `dotnet build src/Meridian.Ui.Services/Meridian.Ui.Services.csproj -c Release`
  - `dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release -p:TargetFramework=net10.0-windows` (on Windows)
  - `dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release -p:TargetFramework=net10.0-windows` (on Windows)
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21851485930/job/63058846153
- **Status**: fixed
- **Fixed in**: commit cec548e

### AI-20260212-codecov-directory-mismatch
- **Area**: CI/GitHub Actions/codecov
- **Symptoms**: GitHub Actions step "Upload coverage reports" fails silently or reports no coverage found. The workflow completes but Codecov doesn't receive coverage data. In pr-checks.yml, step 5 (Upload coverage reports) fails to find coverage files.
- **Root cause**: The `dotnet test` command outputs coverage files to a directory specified by `--results-directory` parameter, but the `codecov-action` configuration uses a different directory path. For example, pr-checks.yml had `--results-directory ./artifacts/test-results` but codecov was configured with `directory: ./coverage`.
- **Prevention checklist**:
  - [ ] When modifying test commands with `--results-directory`, also update the codecov upload step
  - [ ] Use the `files:` parameter with glob pattern instead of `directory:` for codecov-action: `files: ./artifacts/test-results/**/coverage.cobertura.xml`
  - [ ] Verify consistency: the path in `files:` must match the path in `--results-directory`
  - [ ] Check that diagnostics artifact upload also references the correct coverage path
  - [ ] Search for all codecov-action usages: `grep -rn "codecov-action" .github/workflows/`
- **Verification commands**:
  - `grep -A10 "dotnet test" .github/workflows/pr-checks.yml | grep "results-directory"`
  - `grep -A3 "codecov-action" .github/workflows/pr-checks.yml | grep -E "(directory|files)"`
  - `dotnet test Meridian.sln --collect:"XPlat Code Coverage" --results-directory ./test-results && ls -la ./test-results/**/coverage.cobertura.xml`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21938525658/job/63358083776#step:5:1
- **Status**: fixed
- **Fixed in**: commit ad97ee2

### AI-20260212-conditional-job-dependency
- **Area**: workflows/GitHub Actions
- **Symptoms**: Workflow jobs with `if: always()` fail to run when depending on jobs with conditional execution (`if: startsWith(...)`). The dependent job is skipped even though `always()` is specified, because GitHub Actions treats unmet dependencies (skipped jobs) as a blocking condition.
- **Root cause**: GitHub Actions job dependencies (`needs:`) require all listed jobs to complete successfully or be explicitly handled. When a job is conditionally skipped (e.g., `if: startsWith(github.ref, 'refs/tags/v')`), any job depending on it will also be skipped unless proper conditional logic is used. The `if: always()` condition means "run regardless of previous job failures" but not "run even if dependencies are skipped."
- **Prevention checklist**:
  - [ ] When a job has `needs:` dependencies, verify all dependent jobs run in the same conditions or have proper handling
  - [ ] Never depend on conditionally-executed jobs (with `if:` conditions) from jobs that always run
  - [ ] If cleanup jobs need to run `always()`, only depend on jobs that also run unconditionally
  - [ ] Use conditional expressions in dependencies: `if: always() && needs.job-name.result != 'skipped'`
  - [ ] Document job dependencies with comments explaining conditional logic
  - [ ] Test workflows on both tag and non-tag branches to verify all jobs execute as expected
- **Verification commands**:
  - `grep -A5 "needs:" .github/workflows/*.yml | grep -B5 "if:"`
  - `python3 -c "import yaml; yaml.safe_load(open('.github/workflows/desktop-builds.yml'))"`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21958711610/job/63429967664
- **Status**: fixed
- **Fixed in**: commit 4f6088f

---

### AI-20260212-wpf-globalusings-missing-directives
- **Area**: build/desktop-ui
- **Symptoms**: WPF project fails to compile with 80 CS0246 errors like "The type or namespace name 'ShortcutInvokedEventArgs' could not be found", "The type or namespace name 'ApiClientService' could not be found". NotificationService fails with CS0535 "does not implement interface member".
- **Root cause**: GlobalUsings.cs was updated (commit d9b43dc) to remove `global using Meridian.Ui.Services.Services;` to avoid namespace conflicts with WPF-specific services. Files that reference types from this namespace now need explicit using directives.
- **Prevention checklist**:
  - [ ] After modifying GlobalUsings.cs, verify all files in the project still compile
  - [ ] When removing global usings, search for all usages of types from that namespace
  - [ ] Add explicit using directives to files that need removed global types
  - [ ] For WPF files: add `using Meridian.Wpf.Services;` for WPF services
  - [ ] For shared types: add `using UiServices = Meridian.Ui.Services.Services;` and type aliases
  - [ ] Handle type ambiguities (e.g., NotificationType) with explicit aliases
  - [ ] Test both local and CI builds after GlobalUsings changes
- **Verification commands**:
  - `dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj`
  - `grep -r "using Meridian.Wpf.Services;" src/Meridian.Wpf/Views/`
  - `grep -r "using UiServices" src/Meridian.Wpf/Services/`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21959216554/job/63431802067
- **Status**: fixed
- **Fixed in**: commit 5ea62c8

### AI-20260213-nullable-value-property-misuse
- **Area**: build/C#/nullable types
- **Symptoms**: Build fails with CS1061 errors: "'double' does not contain a definition for 'Value' and no accessible extension method 'Value' accepting a first argument of type 'double' could be found". This occurs when accessing `.Value` on nullable value types after using the null-forgiving operator (`!`), or when using `out var` with generic methods that return `T?` where the compiler fails to properly infer the nullable type.
- **Root cause**: When `TryGetFromNewest` was called on a `CircularBuffer<double>`, the `out T? value` parameter became `out double? value`, making `fromValue` and `toValue` of type `double?` (nullable double). The Windows C# compiler has a bug where it incorrectly infers `out var` as `double` instead of `double?` when the out parameter is `T?` for a value type.
- **Structural fix (commit 49b2916)**: Changed API signature from `out T? value` to `out T value` with `[MaybeNullWhen(false)]` attribute. This eliminates the entire category of nullable value type inference issues because there's no longer a nullable generic out parameter. The bool return value is the presence/absence signal, following standard .NET TryX pattern. This is the recommended approach because:
  1. Eliminates Windows compiler inference bug entirely
  2. Follows idiomatic .NET patterns (like Dictionary.TryGetValue)
  3. Allows safe use of `out var` everywhere
  4. No defensive null checks needed when true is returned
  5. Prevents future regressions structurally
- **Prevention checklist**:
  - [ ] For Try pattern APIs, use `bool TryX(out T value)` with `[MaybeNullWhen(false)]` instead of `bool TryX(out T? value)`
  - [ ] The bool is the presence/absence signal; don't use nullable for that purpose
  - [ ] Assign `default!` on failure path to satisfy nullable reference types analyzer
  - [ ] When updating existing `out T?` APIs, this is a breaking change but eliminates entire bug class
  - [ ] Test builds on both Linux and Windows after any changes to nullable type handling
- **Structural fix pattern**:
  ```csharp
  public bool TryGetFromNewest(int offsetFromNewest, [MaybeNullWhen(false)] out T value)
  {
      if (offsetFromNewest < 0 || offsetFromNewest >= _count)
      {
          value = default!;  // Use default! to satisfy analyzer
          return false;
      }

      value = _buffer[index];
      return true;
  }

  // Call site - clean and simple, works everywhere
  if (!buffer.TryGetFromNewest(fromOffset, out var fromValue))
      return null;

  // fromValue is T (e.g., double), no nullable inference involved
  ```
- **Verification commands**:
  - `dotnet build src/Meridian.Ui.Services/Meridian.Ui.Services.csproj -c Release`
  - `dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release -p:TargetFramework=net10.0-windows`
  - `CircularBuffer` itself was removed on 2026-12-25 (only its tests used it); the API pattern above still applies.
- **Source issues**:
  - https://github.com/rodoHasArrived/Meridian/actions/runs/21988186038/job/63527798918#step:5:1 (original)
  - https://github.com/rodoHasArrived/Meridian/actions/runs/21996212289/job/63556782046 (variant)
  - https://github.com/rodoHasArrived/Meridian/actions/runs/21998525615/job/63564824033#step:5:1 (regression)
- **Status**: fixed
- **Fixed in**: commit 49b2916 — changed API to eliminate nullable generic out parameter
- **Note**: This issue regressed multiple times (1e2ea1d, 5756479, 1802ea9, bf67ed5, e920c34) when using workarounds. The structural fix eliminates the problem at the API design level.

---

### AI-20260214-preflight-config-check-ci-failure
- **ID**: AI-20260214-preflight-config-check-ci-failure
- **Area**: CI/build/preflight
- **Symptoms**: Build Observability workflow fails with error "FAILED preflight :: config/appsettings.json missing (run make setup-config)" even though the file is tracked in git. The preflight check fails in CI environments where the config file isn't needed.
- **Root cause**: The preflight check in `build/python/diagnostics/preflight.py` unconditionally requires `config/appsettings.json` to exist. This is appropriate for local development (where the file is needed for running the application) but not for CI environments where only building is required. The config file is gitignored but was previously committed, causing confusion.
- **Prevention checklist**:
  - [ ] When adding preflight checks that validate local development setup, make them CI-aware
  - [ ] Check for `CI=true` or `GITHUB_ACTIONS=true` environment variables to skip runtime-only checks
  - [ ] Distinguish between build-time requirements (tools, SDKs) and runtime requirements (config, secrets)
  - [ ] Test preflight checks both locally and in CI-like environments (with CI=true)
- **Verification commands**:
  - `CI=true python3 build/python/cli/buildctl.py build --configuration Release` (should pass preflight even without config file)
  - `python3 -c "import os; os.environ['CI']='true'; from pathlib import Path; import sys; sys.path.insert(0,'build/python'); from diagnostics.preflight import run_preflight; print(run_preflight(Path('.')))"` (should return (True, []))
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/22014850305/job/63614949528#step:5:1
- **Status**: fixed
- **Fixed in**: commit 55d2827; build/python/diagnostics/preflight.py - Added CI detection to skip config check when CI=true or GITHUB_ACTIONS=true

### AI-20260215-maintenance-endpoint-500-for-missing-schedule
- **ID**: AI-20260215-maintenance-endpoint-500-for-missing-schedule
- **Area**: runtime/endpoints
- **Symptoms**: POST `/api/maintenance/schedules/{id}/run` returns HTTP 500 Internal Server Error instead of 404 when the schedule ID doesn't exist. Integration tests masked this by accepting 500 alongside 404 with a catch-all that passed unconditionally (`true.Should().BeTrue()`).
- **Root cause**: `ScheduledArchiveMaintenanceService.TriggerScheduleAsync()` throws `KeyNotFoundException` for non-existent schedules. The endpoint handler did not catch this exception, so it propagated as an unhandled 500 error. The test was written to tolerate this by accepting `InternalServerError` and using a tautological catch-all.
- **Prevention checklist**:
  - [ ] When implementing endpoints that accept entity IDs, always handle `KeyNotFoundException` and return 404
  - [ ] Never write tests with `true.Should().BeTrue()` inside catch blocks — these are tautological and mask real failures
  - [ ] Tighten endpoint test status code assertions: avoid accepting 4–5 different codes when only 1–2 are correct
  - [ ] Check that all CRUD endpoints consistently return 404 for non-existent entities
- **Verification commands**:
  - `dotnet test tests/Meridian.Tests --filter "FullyQualifiedName~MaintenanceEndpointTests"`
- **Status**: fixed
- **Fixed in**: `src/Meridian.Ui.Shared/Endpoints/MaintenanceScheduleEndpoints.cs` — added `catch (KeyNotFoundException)` returning `Results.NotFound()`. Tests tightened to assert 404 instead of 500.

### AI-20260215-tautological-test-assertions
- **ID**: AI-20260215-tautological-test-assertions
- **Area**: tests/quality
- **Symptoms**: Several tests contained `true.Should().BeTrue()` inside catch-all blocks, making them incapable of ever failing. Other tests asserted `ThrowAsync<Exception>()` (the base type) which is trivially satisfiable by any error.
- **Root cause**: When writing tests for endpoints or services that return implementation-dependent results, agents used overly permissive assertions to avoid test failures rather than fixing the underlying code.
- **Prevention checklist**:
  - [ ] Never use `true.Should().BeTrue()` or equivalent no-op assertions
  - [ ] Never catch exceptions in test bodies without asserting on the exception type or message
  - [ ] Assert specific exception types (`ThrowAsync<OperationCanceledException>()`) rather than `ThrowAsync<Exception>()`
  - [ ] Tests should fail when the system behaves incorrectly — if a test can't fail, it provides no value
  - [ ] Audit tests for bare `catch {}` blocks that silently pass
- **Status**: fixed
- **Fixed in**: `MaintenanceEndpointTests.cs`, `WpfDataQualityServiceTests.cs`, `ConnectionServiceTests.cs` — removed tautological assertions, tightened status code checks, added real assertions

### AI-20260216-github-actions-shell-powershell
- **ID**: AI-20260216-github-actions-shell-powershell
- **Area**: build/ci/github-actions
- **Symptoms**: GitHub Actions workflow fails on Windows runners with PowerShell parsing error: "Missing expression after unary operator '--'". The error occurs when a multi-line `run:` step uses backslash (`\`) for line continuation without specifying the shell.
- **Root cause**: GitHub Actions defaults to PowerShell on Windows runners. PowerShell uses backtick (`` ` ``) for line continuation, not backslash (`\`). When a workflow step uses bash-style backslash continuation without `shell: bash`, PowerShell interprets `--no-restore \` as attempting to use `--` as a unary operator, causing a parse error.
- **Prevention checklist**:
  - [ ] When writing multi-line `run:` steps with backslash (`\`) line continuation, always specify `shell: bash`
  - [ ] Check reusable workflows that run on multiple platforms (ubuntu, windows, macos) for missing shell specifications
  - [ ] Review existing steps in the same workflow file for consistency in shell specification
  - [ ] If using PowerShell-specific syntax, use `shell: pwsh` and backtick (`` ` ``) for line continuation
  - [ ] Validate workflow YAML syntax after changes: `python3 -c "import yaml; yaml.safe_load(open('.github/workflows/file.yml'))"`
- **Verification commands**:
  - `grep -r "run: |" .github/workflows/*.yml | grep -v "shell:"` (should return no multi-line bash commands without shell specification)
  - `python3 -c "import yaml; yaml.safe_load(open('.github/workflows/reusable-dotnet-build.yml'))"`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/22047221887/job/63698175553
- **Status**: fixed
- **Fixed in**: `.github/workflows/reusable-dotnet-build.yml` line 121 — added `shell: bash` to the Build step

### AI-20260220-cs0104-backfill-result-ambiguity
- **ID**: AI-20260220-cs0104-backfill-result-ambiguity
- **Area**: build/namespaces
- **Symptoms**: Build fails with CS0104 around `BackfillResult` when endpoint code imports multiple backfill-related namespaces and also aliases the result type. Before the ownership split this involved `Meridian.Application.Backfill.BackfillResult`; the shared result payload now lives in `Meridian.Contracts.Backfill.BackfillResult`.
- **Root cause**: Backfill endpoint code often needs Application-owned `BackfillRequest` plus Contracts-owned `BackfillResult`. Importing broad namespaces alongside aliases can still make intent unclear and can surface ambiguous-type failures when similarly named DTOs are added. Keep request/result ownership explicit.
- **Prevention checklist**:
  - [ ] When two imported namespaces contain types with the same name, do NOT import both namespaces — import only one and use aliases for types from the other
  - [ ] Search for duplicate type names across namespaces before adding new `using` directives: `grep -rn "class TypeName\|record TypeName" src/ --include="*.cs"`
  - [ ] When adding a new type to `Contracts.Api`, check if a type with the same name exists in `Application.Backfill` or `Contracts.Backfill`
  - [ ] Prefer fully qualified names or using aliases over importing both conflicting namespaces
- **Verification commands**:
  - `dotnet build src/Meridian.Ui.Shared/Meridian.Ui.Shared.csproj -c Release`
  - `grep -rn "using Meridian.Application.Backfill;" src/Meridian.Ui.Shared --include="*.cs"` (endpoint files should prefer explicit aliases when they only need `BackfillRequest`)
- **Source issue**: CI build failure
- **Status**: fixed
- **Fixed in**: `BackfillEndpoints.cs` and `BackfillCoordinator.cs` — keep explicit ownership for Application `BackfillRequest`, Contracts `BackfillResult`, and Storage `BackfillStatusStore`

### AI-20260305-cs0266-narrowing-type-cast
- **ID**: AI-20260305-cs0266-narrowing-type-cast
- **Area**: build/types
- **Symptoms**: Build fails with `error CS0266: Cannot implicitly convert type 'int' to 'ushort'. An explicit conversion exists (are you missing a cast?)`. This occurred in `TradeDataCollector.cs` inside `RemoveFromRollingWindow` when assigning `Math.Max(0, state.TradeCount - 1)` to a `ushort` field.
- **Root cause**: C# arithmetic on `ushort` operands promotes both operands to `int` before performing the operation. `Math.Max(int, int)` also returns `int`. The result cannot be implicitly narrowed back to `ushort` even when the value is guaranteed to fit. An explicit `(ushort)` cast is required. This is the same narrowing rule that applies to `byte`, `sbyte`, and `short` fields.
- **Prevention checklist**:
  - [ ] When decrementing (or performing arithmetic on) fields typed `ushort`, `short`, `byte`, or `sbyte`, always add an explicit narrowing cast: `(ushort)(value - 1)` or `(ushort)Math.Max(0, value - 1)`
  - [ ] When an enum backing type of `byte` is used and values exceed `byte.MaxValue` (255), change the backing type to `int` instead of keeping `byte`
  - [ ] After changing field types to a narrower type, build immediately: `dotnet build src/Meridian.Domain -c Release /p:EnableWindowsTargeting=true`
  - [ ] Search for arithmetic expressions on narrow integer fields before committing: `grep -rn "ushort\|: byte" src/ --include="*.cs"`
- **Verification commands**:
  - `dotnet build Meridian.sln -c Release /p:EnableWindowsTargeting=true 2>&1 | grep -E "error CS0266|Error\(s\)"`
  - `dotnet test tests/Meridian.Tests -c Release /p:EnableWindowsTargeting=true --filter "Domain"`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/22709535738/job/65984383245#step:6:1
- **Status**: fixed
- **Fixed in**: `src/Meridian.Domain/Collectors/TradeDataCollector.cs` line 381 — added `(ushort)` cast: `state.TradeCount = (ushort)Math.Max(0, state.TradeCount - 1);`. Also `src/Meridian.Platform/Results/ErrorCode.cs` (then `src/Meridian.Application/Results/`) — changed backing from `byte` to `int` since error codes use values up to 8005, which exceeds `byte.MaxValue` (255).

### AI-20260220-regex-hyphen-character-class
- **ID**: AI-20260220-regex-hyphen-character-class
- **Area**: build/ci/github-actions
- **Symptoms**: Ticker data collection workflow fails with "Input validation failed: one or more symbols contain unsupported characters" for hyphenated preferred share symbols like PCG-PA, PCG-PB, PCG-PC even after normalization to uppercase.
- **Root cause**: In the bash `grep -E` character class `[A-Z0-9.\-^=]`, the `\-` escape sequence is placed between `.` and `^`. POSIX ERE interprets this as a potential range `\-^`, which does not match the hyphen character in uppercase symbols like PCG-PA. Hyphens in a bracket expression are only guaranteed to be treated as literals when placed at the start or end of the character class.
- **Prevention checklist**:
  - [ ] In regex character classes, always place the literal hyphen at the **end** of the class (e.g., `[A-Z0-9.^=-]`) or at the start
  - [ ] Never use `\-` in the middle of a character class — use `-` at the end instead
  - [ ] When supporting stock tickers, the validation pattern must allow: uppercase letters (A-Z), digits (0-9), dot (BRK.A), hyphen (PCG-PA), caret (^GSPC), and equals (=SPX)
  - [ ] Test validation patterns with hyphenated preferred share symbols: `echo "PCG-PA" | grep -E '^[A-Z0-9.^=-]+$'`
- **Verification commands**:
  - `echo "PCG-PA" | grep -E '^[A-Z0-9.^=-]+$' && echo "OK" || echo "FAIL"`
  - `printf 'PCG-PA\nPCG-PB\nBRK.A\n^GSPC\n=SPX' | grep -Ev '^[A-Z0-9.^=-]+$' | wc -l` (should return 0)
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/21857738217/job/64242040198 (original, Feb 10) and https://github.com/rodoHasArrived/Meridian/actions/runs/22083541882/job/64238547291 (recurrence, Feb 20)
- **Status**: fixed
- **Fixed in**: `.github/workflows/ticker-data-collection.yml` line 97 — changed `grep -qEv '^[A-Z0-9.\-^=]+$'` to `grep -Ev '^[A-Z0-9.^=-]+$'` (hyphen moved to end of character class); also improved to capture and display the invalid symbols before rejecting

### AI-20260306-enum-byte-backing-overflow
- **ID**: AI-20260306-enum-byte-backing-overflow
- **Area**: build/types
- **Symptoms**: Build fails with CS0031 ("Constant value 'X' cannot be converted to a 'byte'") across many files. Category-ranged enum values (1000–8005) far exceed the byte range (0–255). All downstream consumers and tests also fail to compile.
- **Root cause**: An optimization pass changed `public enum ErrorCode : int` to `public enum ErrorCode : byte` without checking whether the existing values fit in a byte. The values in `ErrorCode` use a category-based numbering scheme (General=1000s, Validation=2000s, …, Storage=8000s) that requires at minimum a 16-bit backing type.
- **Prevention checklist**:
  - [ ] Before narrowing any enum backing type, grep its values and confirm max value ≤ type max: `grep -E '= [0-9]+' src/.../ErrorCode.cs | awk -F'= ' '{print $2+0}' | sort -n | tail -1`
  - [ ] Never use `byte` as a backing type for category-ranged error/status enums; prefer `int` (default) unless values are explicitly documented to fit in the smaller type
  - [ ] After changing an enum backing type, run a full build immediately: `dotnet build Meridian.sln -c Release /p:EnableWindowsTargeting=true`
  - [ ] Check all tests that cast integer literals to the enum (e.g., `(DataSourceKind)999`): literals must fit in the backing type
- **Verification commands**:
  - `dotnet build Meridian.sln -c Release /p:EnableWindowsTargeting=true`
  - `grep -E ': byte' src/Meridian.Platform/Results/ErrorCode.cs` (should return no results — backing type must be int)
  - `grep -E 'ErrorCode\.' src/ -r --include="*.cs" | grep -v '//\|\.cs:' | head -5`
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/22710880501/job/65983564475#step:6:1
- **Status**: fixed
- **Fixed in**: `src/Meridian.Platform/Results/ErrorCode.cs` (then `src/Meridian.Application/Results/`) — changed `: byte` to `: int`; `src/Meridian.Domain/Collectors/TradeDataCollector.cs` — added `(ushort)` cast on `Math.Max(0, TradeCount - 1)`; `tests/…/MarketDataClientFactoryTests.cs` — changed `(DataSourceKind)999` to `(DataSourceKind)200` (999 > 255); `tests/…/OptionContractSpecTests.cs` — removed `[InlineData(-1)]` (ushort cannot be negative); `tests/…/CanonicalizationGoldenFixtureTests.cs` — added `(byte)` cast for `canonicalizationVersion` comparison

### AI-20260317-cs0104-backtesting-marketevent-ambiguity
- **ID**: AI-20260317-cs0104-backtesting-marketevent-ambiguity
- **Area**: build/namespaces
- **Symptoms**: Build fails with 11 CS0104 errors: "'MarketEvent' is an ambiguous reference between 'Meridian.Contracts.Domain.Events.MarketEvent' and 'Meridian.Domain.Events.MarketEvent'" across `BacktestEngine.cs`, `IFillModel.cs`, `BarMidpointFillModel.cs`, `OrderBookFillModel.cs`, and `MultiSymbolMergeEnumerator.cs`. The entire `Meridian.Backtesting` project fails to compile, causing CI test suite failure.
- **Root cause**: `GlobalUsings.cs` in the Backtesting project imported `global using Meridian.Contracts.Domain.Events;`. Individual source files within the same project also imported `using Meridian.Domain.Events;`. Both namespaces define a `MarketEvent` type, producing an unresolvable ambiguity (CS0104) at every usage site. The Backtesting engine exclusively uses `Domain.Events.MarketEvent` (the richer type with `StampReceiveTime`, `EstimatedLatencyMs`, `EffectiveSymbol`, etc.), making the `Contracts.Domain.Events` global import redundant and harmful.
- **Prevention checklist**:
  - [ ] When editing `GlobalUsings.cs`, verify the namespace you are importing does not define types that already exist in other imported namespaces in the same project
  - [ ] When two namespaces define a type with the same name, import only one globally and use explicit `using` directives or fully qualified names for types from the other
  - [ ] After modifying `GlobalUsings.cs`, build the affected project in isolation: `dotnet build src/Meridian.Backtesting/Meridian.Backtesting.csproj -c Release /p:EnableWindowsTargeting=true`
  - [ ] Check for cross-namespace type name conflicts: `grep -rn "class MarketEvent\|record MarketEvent" src/ --include="*.cs"`
  - [ ] The authoritative streaming type is `Meridian.Domain.Events.MarketEvent`; `Contracts.Domain.Events.MarketEvent` is a lighter DTO — never import both globally in the same project
- **Verification commands**:
  - `dotnet build src/Meridian.Backtesting/Meridian.Backtesting.csproj -c Release /p:EnableWindowsTargeting=true`
  - `dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj -c Release /p:EnableWindowsTargeting=true`
  - `grep "Contracts.Domain.Events" src/Meridian.Backtesting/GlobalUsings.cs` (should return no results after fix)
- **Source issue**: https://github.com/rodoHasArrived/Meridian/actions/runs/23176103636, #2005
- **Status**: fixed
- **Fixed in**: `src/Meridian.Backtesting/GlobalUsings.cs` — removed `global using Meridian.Contracts.Domain.Events;`; also added `[assembly: InternalsVisibleTo("Meridian.Backtesting.Tests")]` following the pattern in `src/Meridian.Application/GlobalUsings.cs`

### AI-20260318-cs0433-compile-include-contracts-ambiguity
- **ID**: AI-20260318-cs0433-compile-include-contracts-ambiguity
- **Area**: build/project-structure
- **Symptoms**: WPF desktop build fails with dozens of CS0433 errors: "The type 'X' exists in both 'Meridian.Ui.Services' and 'Meridian.Contracts'" across every Contracts type referenced in the WPF project.
- **Root cause**: `Ui.Services.csproj` used `<Compile Include>` to source-link all Contracts `.cs` files directly into the `Ui.Services` assembly. When the WPF project referenced both `Ui.Services` AND `Backtesting` (which brings in `Contracts.dll` transitively), the same types existed in two assemblies simultaneously, causing unresolvable CS0433 ambiguity at every usage site.
- **Prevention checklist**:
  - [ ] Never use `<Compile Include>` to copy source files from a referenced project into a consuming library — this creates duplicate type definitions when the source project is also referenced transitively elsewhere
  - [ ] Always express library-to-library dependencies as `<ProjectReference>` so MSBuild deduplicates the assembly graph
  - [ ] After wiring a new `<ProjectReference>`, build the full solution: `dotnet build Meridian.sln -c Release /p:EnableWindowsTargeting=true`
  - [ ] If a project conditionally excludes all source on non-Windows (`EnableDefaultCompileItems=false`), ensure the `<ProjectReference>` carries the same platform condition so the stub still compiles
- **Verification commands**:
  - `dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release /p:EnableWindowsTargeting=true`
  - `dotnet build src/Meridian.Ui.Services/Meridian.Ui.Services.csproj -c Release /p:EnableWindowsTargeting=true`
  - `grep -n "<Compile Include=" src/Meridian.Ui.Services/Meridian.Ui.Services.csproj` (should return no results after fix; the `=` distinguishes the XML element from prose comments that mention it)
- **Source issue**: PR "Fix CS0433 type ambiguity errors breaking WPF desktop build"
- **Status**: fixed
- **Fixed in**: `src/Meridian.Ui.Services/Meridian.Ui.Services.csproj` — replaced the entire `<Compile Include>` block sourcing Contracts files with a single `<ProjectReference Include="..\Meridian.Contracts\Meridian.Contracts.csproj" />`

### AI-20260828-doc-health-dashboard-local-regeneration-drift
- **ID**: AI-20260828-doc-health-dashboard-local-regeneration-drift
- **Area**: docs/ci
- **Symptoms**: A docs-only PR reds `verify-docs` and `regenerate-docs` on "Verify whole-repo generated documentation is committed". Regenerating the doc-health dashboard locally the obvious way — `run-docs-automation.py --scripts generate-structure-docs,generate-health-dashboard,generate-workflow-manifest`, exactly as `ci.yml` invokes it — produces `total_lines`/`todo_count` one lower than CI expects, so committing that output reds the same check again on the next push.
- **Root cause**: The profile also runs `generate-structure-docs`, which walks the filesystem rather than the git index. `docs/status/todo-scan-results.json` is gitignored and absent from a clean checkout, but present on a runner because an earlier step in the same job generates it. So a local run drops that filename's line from `docs/generated/repository-structure.md`. The health dashboard then counts one fewer markdown line, and — because the filename contains the substring "todo" — one fewer TODO marker. The two generators are coupled through a generated file that is not in git, which makes the drift check environment-dependent.
- **Prevention checklist**: (1) Reproduce CI's inputs before regenerating — run `scan-todos.py --json-output docs/status/todo-scan-results.json` FIRST, then the full profile; `ci.yml:131` writes that file before the generators run at `:157`, so a clean-checkout run omits a predecessor CI supplies and manufactures the mismatch. (2) Regenerating the dashboard alone is a fallback for markdown-line-count-only changes; prefer the ordered run for anything structural. (3) Never commit a `repository-structure.md` diff whose only change adds or removes a gitignored path — confirm with `git check-ignore -v <path>`. (4) Cross-check regenerated numbers against the failing CI log exactly, not approximately. (5) If local disagrees with CI, regenerate on the untouched base commit in a scratch worktree — no diff there means the divergence is environmental. Detail below.
  - [ ] **Reproduce CI's inputs before regenerating: run `scan-todos.py --json-output docs/status/todo-scan-results.json` first, then the full profile.** CI does exactly this — `ci.yml:131` writes that file in the "Validate TODO registry contract" step, and the generators do not run until `:157`, so on a runner the file always exists by then. Running the three-generator command on a clean checkout omits a predecessor CI supplies, which is what manufactures the mismatch; it is not an inherent divergence
  - [ ] Regenerating the dashboard alone (`generate-health-dashboard.py`), leaving `docs/generated/repository-structure.md` at its committed state, is the fallback when only markdown line counts changed — correct output, but it sidesteps the sequence rather than exercising it, so prefer the ordered run above when validating anything structural
  - [ ] Never commit a `repository-structure.md` diff whose only change is adding or removing a gitignored artifact path — confirm with `git check-ignore -v <path>` before including it
  - [ ] Cross-check the regenerated numbers against the values the failing CI log printed; they must match exactly, not approximately
  - [ ] If a local regeneration disagrees with CI, regenerate on the untouched base commit in a scratch worktree first — no diff there means the divergence is environmental, not caused by your change
- **Verification commands**: reproduce `ci.yml`'s invocation exactly — `--profile core` is NOT it and will not reproduce this failure. Run `python3 build/scripts/docs/scan-todos.py --json-output docs/status/todo-scan-results.json` (ci.yml:131, the predecessor whose absence manufactures the mismatch); then `python3 build/scripts/docs/run-docs-automation.py --scripts generate-structure-docs,generate-health-dashboard,generate-workflow-manifest` (ci.yml:157 — `--scripts` REPLACES a profile; `core` selects ~20 scripts and additional tracked reports, so it regenerates artifacts this failure is not about and can red unrelated gates); then `python3 build/scripts/docs/generate-structure-docs.py --workflows-only --output docs/generated/workflows-overview.md` (ci.yml runs this separately because the automation profile runs structure mode only); then `git diff --exit-code` over the five artifacts, and run the sequence twice to confirm idempotence. Regenerating the dashboard alone CANNOT reproduce the failure or verify the mitigation — that exercises the fallback, not the fix. Note `documentation.yml` uses `--profile core` for its own fuller drift check; that is a different lane and not what reds here. Detail below.
  - `python3 build/scripts/docs/scan-todos.py --json-output docs/status/todo-scan-results.json` — the
    predecessor CI supplies at `ci.yml:131`; without it the next command drops that filename's line
  - `python3 build/scripts/docs/run-docs-automation.py --scripts generate-structure-docs,generate-health-dashboard,generate-workflow-manifest` — the profile as `ci.yml:156` invokes it
  - `python3 build/scripts/docs/generate-structure-docs.py --workflows-only` — the profile runs
    structure mode only, so the workflows overview needs its own invocation (`ci.yml:160`); omitting it
    is how a new workflow file merges green here and reds the documentation lane
  - `git diff --exit-code -- docs/generated/repository-structure.md docs/generated/workflows-overview.md docs/status/doc-health-dashboard.json docs/status/doc-health-dashboard.md docs/status/workflow-drift-report.md`
    — the exact set `ci.yml:161` checks. A diff here whose only change is a gitignored artifact path
    means the predecessor was skipped, not that your change caused it; confirm with
    `git check-ignore -v <path>`
  - *Fallback only*, when nothing structural changed and only markdown line counts moved:
    `python3 build/scripts/docs/generate-health-dashboard.py --output docs/status/doc-health-dashboard.md --json-output docs/status/doc-health-dashboard.json --summary`.
    Correct output, but it sidesteps the coupling rather than exercising it, so it verifies nothing
    about this entry.
- **Source issue**: PR #2857
- **Status**: mitigated
- **Fixed in**: Partially fixed in `build/scripts/docs/generate-health-dashboard.py` (2026-11-09). The tracked dashboard no longer records `total_lines`, `average_lines` or per-file `line_count`; only the untracked `--volatile-json-output` payload has them. The line-count part of this drift is therefore gone. The `todo_count` coupling through `repository-structure.md` is gone since 2026-11-25: that file is now a CI-built output in `delivery.ci_files`, and the dashboard skips every `delivery` output. Since 2026-12-15 the tracked dashboard records no absolute counts at all (files, orphans, headings, TODO markers), only the score and whole-percent ratios; counts are in `--summary` and the untracked `--details-json-output` payload (older spelling `--volatile-json-output`).
- **Fixed in**: Documented here; the coupling itself is unchanged. A durable fix has to reach **both** generators, because each discovers files independently. (1) `generate-structure-docs` should render only tracked paths — `_git_visible_files` (`:153`) already runs `git ls-files`, so the remedy is to stop merging the filesystem walk into that result, not to filter it; merely honoring `.gitignore` would close this instance without making the output a function of the committed repository, since any untracked-but-unignored file would still enter the tree. (2) `generate-health-dashboard` needs the same treatment on its own scan — it walks the filesystem directly (`os.walk` at `:360-373`) with only directory and pattern exclusions, and consults git solely for last-commit dates (`:146-179`), never for discovery, so an untracked unignored `.md` file shifts `total_files`, line and TODO counts, and orphan counts locally while being absent on a clean CI checkout no matter what the structure generator does.
  - `generate-structure-docs` should render only tracked paths. `_git_visible_files` (`:153`) already runs `git ls-files`, so the remedy is to stop merging the filesystem walk into that result rather than to filter it. Merely honoring `.gitignore` would close this instance without making the output a function of the committed repository, since any untracked-but-unignored file would still enter the tree.
  - `generate-health-dashboard` needs the same treatment on its own scan. It walks the filesystem directly (`os.walk` at `:360-373`) with only directory and pattern exclusions, and consults git only for last-commit dates (`:146-179`) — never for discovery. So an untracked, unignored `.md` file shifts `total_files`, line and TODO counts, and orphan counts locally while being absent on a clean CI checkout, no matter what the structure generator does.

### AI-20260828-pr-body-rewrite-drops-phase-marker
- **ID**: AI-20260828-pr-body-rewrite-drops-phase-marker
- **Area**: ci/governance
- **Symptoms**: `scope-gate` reds on a PR that has been passing it for many pushes, with `##[error]No phase declaration found. Provide --phase/--dispatch-phase, a 'phase:PRx' label, or a PR body marker like '<!-- phase:PR2 -->'.` Nothing in the diff touches roadmap tooling or workflows, and the immediately preceding pushes on the same branch passed the same check.
- **Root cause**: The phase is declared by an HTML comment marker (`<!-- phase:PRx -->`, `PR1` on the PR that produced this entry) in the pull-request body. HTML comments are invisible in every rendered view of the PR, so rewriting the body — to refresh a stale summary, say — silently drops the marker unless it is deliberately carried across. When this entry was first written the check did not run on body edits, so a rewrite that dropped the marker only failed on the *next* code push, which made the two events easy to disconnect. The workflow now also runs on `edited`, `labeled`, `unlabeled` and `ready_for_review` (`roadmap-source-docs.yml:13`), but it skips the job entirely while the PR is a draft (`:52`). So on a ready PR a marker-dropping edit fails immediately, and on a draft PR the failure surfaces when the PR is marked ready for review.
- **Prevention checklist**: (1) When rewriting a PR body, write `<!-- phase:PRx -->` as the first line unconditionally, using the phase THIS PR declares — never a hardcoded one; hardcoding `PR1` onto a PR2–PR9 PR silently narrows scope and onto a PR0 PR silently widens it. (2) Establish the phase from `--phase`/dispatch input, the `phase:PRx` label, or the roadmap phase the change belongs to — if you can determine none of these, do not rewrite the body at all. (3) Prefer a `phase:PRx` label: it is visible in the UI, survives body rewrites, and outranks the body in `resolve_phase`. (4) Never confirm the marker via GitHub MCP `pull_request_read` method `get` — it strips HTML comments, so a marker that IS present returns invisible. (5) Never treat the latest `scope-gate` log as evidence about the current body. (6) A job re-run will not clear the failure. Ordering matters: the first three remove the need to detect the marker at all, and everything that tries to read it back has failed at least once. Detail below.
  - [ ] **Write the marker unconditionally — for *this PR's* phase, never a hardcoded one.** When rewriting a PR body, emit `<!-- phase:PRx -->` as the first line without first checking whether it is there, where `PRx` is the phase this pull request actually declares. It is idempotent and removes the read-back entirely. This is the primary rule: construct, do not verify. **Hardcoding a phase is worse than the bug it fixes** — `resolve_phase` prefers a label but otherwise takes the body value (`enforce_phase_scope.py:134-150`), so writing `PR1` onto a PR2–PR9 PR silently rejects in-scope changes against PR1's narrower allowlist, and writing it onto a PR0 PR silently *broadens* the allowed scope
  - [ ] **Establish the phase from a source you can actually read**, in this order: an explicit `--phase`/dispatch input; the `phase:PRx` label; or the roadmap phase the change belongs to, which the author knows independently of the body. **If you cannot determine the phase and cannot read the body, do not rewrite the body at all** — a rewrite is exactly the operation that can silently downgrade or widen scope, and no summary refresh is worth that
  - [ ] **Prefer a `phase:PRx` label.** It is visible in the PR UI, survives body rewrites, and outranks the body in `resolve_phase`, so it makes the body marker non-load-bearing and removes the guesswork above. Where a label is available this whole failure mode goes away
  - [ ] Do not expect a job re-run to clear a failure once it happens — see the recovery note below
  - [ ] Do not try to confirm the marker by reading the body through GitHub MCP `pull_request_read` (method `get`): it returns the body with HTML comments **stripped**, so a marker that is really there comes back invisible. This recurred on PR #2857 *after* this entry was written — the returned body began `\n\n## Summary`, the two leading newlines being exactly where `<!-- phase:PR1 -->` sat
  - [ ] Do not treat the latest `scope-gate` log as evidence about the *current* body either — see below for why it is a post-push confirmation only
- **Verification commands**: there is no sound pre-push check — two successive attempts to write one were both unsound, so rely on constructing the marker, not confirming it. POST-PUSH ONLY: read the `scope-gate` job log for `Phase scope gate passed for PRx (source: …)` and check the phase named is the one the PR intends — a wrong phase passes just as loudly, against the wrong allowlist; `source:` names what the gate resolved (`pr_body`, `labels`, `dispatch`). That log is evidence about the event payload that triggered the run (`PR_BODY`/`PR_LABELS` at `roadmap-source-docs.yml:84-85`). The workflow lists `types: [opened, synchronize, reopened, ready_for_review, edited, labeled, unlabeled]` (`:13`), so on a non-draft PR a body edit or label change starts a fresh run against the current body and labels; read the log of the run triggered by your latest edit. On a draft PR the `scope-gate` job is skipped for every event (`:52`), so a `skipped` conclusion proves nothing about the marker; the first real evaluation is the `ready_for_review` run. Detail below.
  - **Post-push confirmation** — the only sound read. After a push, read the `scope-gate` job log for
    `Phase scope gate passed for PRx (source: …)`. Check the phase it names is the one the PR intends —
    a wrong phase passes the gate just as loudly as a right one, against the wrong allowlist.
    `source:` names the declaration the gate actually
    resolved (`pr_body`, `labels`, or `dispatch`). This is valid evidence **about the event payload
    that triggered that run**. The workflow now triggers on `edited`, `labeled`, `unlabeled` and
    `ready_for_review` as well as `opened`, `synchronize` and `reopened` (`:13`), so on a non-draft PR
    each body or label change produces its own run against the current body. Match the run to your
    latest edit before trusting it. While the PR is a draft the job is skipped (`:52`); a `skipped`
    conclusion is not a pass.
  - Consequently: on a non-draft PR, the run triggered by your body edit is the confirmation. If it
    errors with `No phase declaration found`, restore the marker by editing the body again (or add a
    `phase:PRx` label). That edit emits a fresh `edited` or `labeled` event carrying the current
    payload, so it needs no commit and no close/reopen, for automated contributors and human authors
    alike. On a draft PR, write the marker before marking it ready; the `ready_for_review` run is the
    first evaluation. See the recovery note below for why a job re-run cannot substitute.
  - `grep -n "PHASE_BODY\|PHASE_LABEL" tools/roadmap/enforce_phase_scope.py` to confirm the accepted forms.
  - **Why no pre-push check is listed.** A raw, comment-preserving read of the current body would be
    the right check, but no tool available in this environment performs one: MCP `pull_request_read`
    strips HTML comments, and there is no `gh` CLI or direct API access. A human, or an agent with raw
    API access, should read the body bytes and confirm `<!-- phase:` directly. Everyone else should
    rely on writing the marker unconditionally.
  - **The pattern this entry kept repeating, recorded because it outlives the specific bug.** Two
    consecutive review rounds on PR #2857 found the verification step unsound, each time for a
    different reason and each time in the *replacement* for the previous one: first it read a
    sanitized copy of the body (comments stripped), then it read a stale snapshot of it (a log from
    before the edit). Both answered a question about the past and were treated as answering the
    present. When a check is hard to get right twice, stop trying to observe the state and make the
    state unconditional instead.
- **Source issue**: PR #2857
- **Status**: fixed
- **Fixed in**: Retired 2026-11-26 — the `scope-gate` job and `tools/roadmap/enforce_phase_scope.py` were removed, so pull requests no longer declare a phase. The detail below is kept as history.
- **Fixed in**: Documented here. The recovery is the part worth recording, because the obvious one does not work: `.github/workflows/roadmap-source-docs.yml:84-85` passes `PR_LABELS` and `PR_BODY` from `github.event.pull_request.*`, which is the **event payload captured when the run was triggered**. Re-running the failed job replays that same stale payload, so neither restoring the body marker nor adding a label takes effect on a re-run. Clearing it requires a fresh `pull_request` event. The workflow now declares `types: [opened, synchronize, reopened, ready_for_review, edited, labeled, unlabeled]` (`:13`), so **editing the PR body to restore the marker, or adding a `phase:PRx` label, is itself the fresh event**: it carries the current body and labels, needs no commit, and needs no close/reopen. Use it whatever your role. A genuine `synchronize` push also works; never push an empty commit to manufacture one. On a draft PR the job is skipped (`:52`) until `ready_for_review`. Correction recorded 2026-11-25: earlier versions of this entry said the workflow used the default `types` set, so a body edit triggered nothing and the only recoveries were the next code push or a human close/reopen. That stopped being true once `edited`, `labeled` and `unlabeled` were added to `types`, which predates the 2026-11-25 review. The draft skip and `ready_for_review` trigger came later, in #3781.
  - **Edit the PR body (or add a `phase:PRx` label).** The `edited` or `labeled` event starts a fresh run with the current payload (`:13`). This is the recovery for everyone, automated contributors included: it needs no commit and no close/reopen.
  - **A `synchronize` push** also works when a genuine change is next. Never push an empty commit to manufacture one.
  - **Draft PRs:** the job is skipped on every event while the PR is a draft (`:52`). Restore the marker before marking the PR ready; the `ready_for_review` run evaluates it.

### AI-20260916-phase-scope-check-passes-vacuously-on-staged-changes
- **ID**: AI-20260916-phase-scope-check-passes-vacuously-on-staged-changes
- **Area**: ci/governance
- **Symptoms**: `python3 tools/roadmap/enforce_phase_scope.py --phase PRx` prints `Phase scope gate passed for PRx` locally, and the hosted `scope-gate` then fails on the same change with `--- violating-files` naming paths the phase does not allow. The local run and the CI run disagree completely, on the same working tree.
- **Root cause**: `get_changed_files` runs `git diff --name-only <base>...<head>` (`enforce_phase_scope.py:105-106`) with `--head-ref` defaulting to `GITHUB_SHA` or `HEAD` (`:164`). A **staged but uncommitted** change is in the index, not in `HEAD`, so the three-dot diff sees none of it: the gate evaluates an empty file list and passes vacuously. Running the check after `git add -A` but before `git commit` — the natural moment, right when you are assembling the change — is exactly when it is blind. The same applies to unstaged edits.
- **Prevention checklist**: (1) Run the gate **after committing**, never between `git add` and `git commit`. (2) Pass the refs explicitly — `--base-ref origin/main --head-ref HEAD` — and `git fetch origin main` first, so the base is not a stale local ref. (3) Sanity-check that the run is not vacuous: a passing run on a real change prints an allowlist; if you cannot see the change reflected, assume it saw nothing. (4) Remember the allowlists are **cumulative and path-prefixed** (`:26-41`): `PR7` is `PR6 + src/**`, so a top-level directory such as `Meridian Design System/` is covered by **no tier below `PR9` (`**`)** — vendored packages outside `docs/`, `src/`, `build/`, `tests/`, `scripts/`, `schemas/` and `.github/` all fall in that gap.
- **Source issue**: PR #2977
- **Status**: fixed
- **Fixed in**: Retired 2026-11-26 — the `scope-gate` job and `tools/roadmap/enforce_phase_scope.py` were removed, so pull requests no longer declare a phase. The detail below is kept as history.
- **Fixed in**: Documented here. The failure mode is a verification that answers a question about `HEAD` while the author is asking about the working tree — the same shape as `AI-20260828-pr-body-rewrite-drops-phase-marker`, where the check read a sanitized or stale copy of the thing it claimed to be checking. When a local gate and its hosted counterpart disagree, suspect the inputs differ before suspecting the logic does.


### AI-20261130-ci-ratchets-trip-on-first-push
- **ID**: AI-20261130-ci-ratchets-trip-on-first-push
- **Area**: ci/ratchets
- **Symptoms**: A first push reds `verify-dotnet` or `verify-browser` on a ratchet the change never meant to touch. Four of 20 failed Claude runs in the 2026-11-29 agent-effectiveness review: the god-file limit on `workstation-endpoints.ts`, `rawBrowseTable`, the inline-SHA256 baseline, the versioned container-key literal, and the Ui.Shared service growth ceiling.
- **Root cause**: Each ratchet only allows its count to stay level or shrink. The change grew a file past its cap, added a new instance of a pattern the baseline is burning down, or added a type to a folder with a ceiling. The agent did not run the ratchet locally, because the ratchets run inside the `scripts/ci.sh` lanes rather than in the test project it was focused on.
- **Prevention checklist**: Before the first push, run the ratchets for each lane you touched and use the shared fix, not a baseline bump. (1) **God-file limit**: `check-file-size.py` fails any non-baselined file over 2,000 lines and any baselined file above its cap in `build/config/file-size-baseline.json`. Split the file by responsibility, for example into a `name.part.ts` module or a C# partial; do not raise the cap. (2) **`rawBrowseTable`, `adHocStatusBadge`, `localDisplayFormatter` and `bareMoneyFormatter`** (`src/Meridian.Ui/dashboard/scripts/workstation-governance.mjs`): render browse tables with the shared `TableWorkbench` or `DenseDataTable` primitives in `src/components/meridian/`, use the shared status badge, and format numbers and dates with `@/lib/format`. Render money with `FinancialValue` (or another passport-bearing primitive such as `AmountPassportTrigger` or `PositionAmount`), not a money formatter's text in JSX; the portfolio screen, `TrialBalanceTable` and the retained report amounts admit none, even baselined. (3) **Inline SHA-256** (`check-inline-sha256.py`): call `Meridian.Contracts.Integrity.Sha256Digest` instead of `SHA256.HashData` or `SHA256.Create()` (`ComputeAsync` and `ComputeBytesAsync` take a stream). (4) **Versioned container-key literal** (`VersionedContainerKeyLiteralRatchetTests`): read the key constants on `SecurityVersionedTerms` instead of spelling `scheduleConventions`, `callSchedule` or `putSchedule`. (5) **Ui.Shared service growth** (`UiSharedServiceGrowthRatchetTests`): put new service-like types in their destination project, not `src/Meridian.Ui.Shared/Services/` or `Evidence/`. When a PR moves types out, lower the ceiling in the same PR. (6) **Dashboard type barrel** (`check-dashboard-type-barrel.py`): re-export each new dashboard `src/types/*.ts` module from `src/types.ts` or list it in `STANDALONE_MODULES` with a reason. (7) **Consolidated-helper ratchet** (`check-duplicate-helpers.py`): call the shared helper instead of copying a private one.
- **Verification commands**: `python3 build/scripts/ci/check-file-size.py`; `python3 build/scripts/ci/check-inline-sha256.py`; `python3 build/scripts/ci/check-dashboard-type-barrel.py`; `python3 build/scripts/ci/check-duplicate-helpers.py`; `npm --prefix src/Meridian.Ui/dashboard run check:workstation`; `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~Meridian.Tests.Architecture"`. Or run the whole lane: `bash scripts/ci.sh --lane verify-fast`.
- **Source issue**: agent-effectiveness-003 (2026-11-29 review)
- **Status**: open
- **Fixed in**: Documented here; CLAUDE.md Critical Rule 14 points agents to this entry before the first push.


### AI-20261219-zero-test-filter-reported-as-pass
- **ID**: AI-20261219-zero-test-filter-reported-as-pass
- **Area**: tests/validation
- **Symptoms**: A change is reported as validated by a filtered test run that executed nothing. `dotnet test --filter "FullyQualifiedName~<Name>"` prints `No test matches the given testcase filter` and exits 0, and before 2026-12-19 `buildctl.py test` recorded that run as `passed` with `0 passed, 0 failed, 0 skipped (of 0)`.
- **Root cause**: VSTest treats an empty selection as success. A misspelled class name, a test added to a different project than the one run, or a file not yet linked into the project (`ExecutionTestSources.props`, `StorageCoreTestSources.props`) all produce an empty selection, and the exit code alone cannot tell that apart from a real pass.
- **Prevention checklist**: (1) Run filtered .NET tests through `python build/python/cli/buildctl.py test --project <csproj> --filter "<expr>"`; it exits 3 and records `failureReason: no-tests-executed` when the TRX holds no result. (2) Read the `Test results: N passed ... (of N)` line and check the tests you added are in the count before writing "Checks actually run". (3) With raw `dotnet test`, add `-- RunConfiguration.TreatNoTestsAsError=true`. (4) A run whose tests were all skipped still exits 0; the skip summary names the reason and that run is not evidence either.
- **Verification commands**: `python3 -m pytest tests/scripts/test_buildctl_validation_runner.py -k "no_test or zero_results or keep_their_outcome"`; `python build/python/cli/buildctl.py test --project tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj --filter "FullyQualifiedName~NoSuchTest"` (expect exit 3).
- **Source issue**: ai-tooling-022 (2026-12-19 AI tooling review)
- **Status**: mitigated
- **Fixed in**: `buildctl.py test` fails a run with zero executed tests. Raw `dotnet test` and the hosted `Targeted Test` workflow still exit 0 on an empty selection.


### AI-20261223-file-move-no-overwrite-is-not-atomic
- **ID**: AI-20261223-file-move-no-overwrite-is-not-atomic
- **Area**: storage/durability
- **Symptoms**: `MarginStressRunStoreConcurrencyTests` occasionally reports two accepted writers on Linux. In use, two saves of one immutable record both report success and the second silently replaces the first.
- **Root cause**: On Linux and macOS `File.Move(source, destination, overwrite: false)` checks whether the destination exists and then calls `rename`, which replaces it. A writer that publishes between the two steps is overwritten. An isolated .NET 10 program with two aligned writers saw both succeed in 17,753 of 20,000 rounds. Windows refuses in one step.
- **Prevention checklist**: (1) Publish write-once files with `ExclusiveFilePublisher.PublishNew` in `Meridian.Core.IO`; it throws `IOException` when the path is taken. (2) A plain `File.Move` is fine when the name is a fresh GUID, when a cross-process lock is held across the existence check and the move, or when every writer of that path writes identical bytes. An in-process semaphore alone is not enough. (3) Test a first-writer-wins rule over many aligned rounds; one round passes by luck.
- **Verification commands**: `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ExclusiveFilePublisherTests|FullyQualifiedName~MarginStressRunStoreConcurrencyTests"`; `git grep -nE "File\.Move\(" -- 'src/*.cs'`.
- **Source issue**: PR #4582 `verify-dotnet` failure, 2026-12-23
- **Status**: fixed
- **Fixed in**: `ExclusiveFilePublisher`, used by the stores that had neither a cross-process lock nor identical content.
