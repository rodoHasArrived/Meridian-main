# Adding a Security Master Asset Class

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-11-26
**Audience:** contributors and agents adding a first-class Security Master kind

This is the checklist for adding a first-class asset class, or for giving a governed CustomAsset
profile a first-class home it can be promoted to. It lists every file a new class touches today and
the tests that fail when one is missed. The canonical-home rules are in
[ADR-022](../adr/022-canonical-asset-class-homes.md); the terms format and version rules are in
[ADR-024](../adr/024-terms-payload-format-and-version-policy.md).

Use `CommitmentGuarantee` or `PrivateFundInterest` as the worked example: search the repository for
the class name and compare each hit with this list.

## 0. Declaration and generated plumbing

Start with one row in `src/Meridian.Contracts/SecurityMaster/SecurityAssetClassDeclarations.cs`
(W11-PACK-002). The row gives the class name, F# asset class, family, sub-type, default issuer type
and risk country, derivative flag, terms-type name (when it is not `<Class>Terms`) and the union-case
documentation. Five marked regions are generated from it; do not edit the code between their
`<generated:id>` markers by hand:

| Region | File |
| --- | --- |
| `security-kind-cases` (the `SecurityKind` case) | `src/Meridian.FSharp/Domain/SecurityMaster.fs` |
| `asset-class-descriptors` (the `AssetClassRegistry` classification row) | same |
| `asset-class-keys` (the `AssetClassRegistry.keyOf` arm) | same |
| `flat-writer-dispatch` (the flat-writer arm) | `src/Meridian.FSharp/Interop.SecurityMaster.fs` |
| `asset-class-names` (the `SecurityAssetClassNames` constant) | `src/Meridian.Contracts/SecurityMaster/SecurityAssetClassCatalog.cs` |

### Check a declaration during development

After adding a row, run this read-only diagnostic from the repository root. It starts from
`SecurityAssetClassDeclarations.All`, so a class with no module or payload still gets a report.

```bash
dotnet test tests/Meridian.Tests -c Release --filter "FullyQualifiedName~SecurityAssetClassIntegrationTests" --logger "console;verbosity=detailed"
```

Each class reports the number of failed checks and names the missing contributions. The
declaration-only `SyntheticNote` test pins 11 gaps. Several can have one cause, such as a missing
module. A missing fixture blocks timing. With a fixture, the timer covers creation through the
second serialization and byte comparison. It excludes build, migration checks and database I/O.
The projection check uses the resulting record and the shipped DDL. Specialized writers still
need their PostgreSQL tests.

For a new family, record the first gap list and any newly discovered gaps on subsequent runs.
Count each distinct missed component once. Measure development time from adding the declaration
to the first passing round trip separately from the milliseconds printed by the test.

### Regenerate and verify

After you add the row and the class module (section 2), regenerate the regions and the flat codec:

```bash
MERIDIAN_ACCEPT_GENERATED_CODEC=1 dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --filter "FullyQualifiedName~SecurityClassPlumbingGenerationTests|FullyQualifiedName~SecurityFlatCodecGenerationTests"
```

Then rebuild and run the same filter without the variable. The
[class-plumbing codegen plan](plans/security-master-class-plumbing-codegen.md) lists the generator,
its checks and the semantic sites it deliberately leaves hand-written.

## 1. F# domain (`src/Meridian.FSharp/`)

| File | What to add |
| --- | --- |
| `Domain/SecurityMaster.fs` | The `<Class>Terms` record. The `SecurityKind` case, the `AssetClassRegistry` classification row and the `keyOf` arm are generated (section 0). |
| `Domain/SecurityClassification.fs` | The `SecuritySubType` case and its label; an `AssetFamily` only when no existing family fits (add the new case name to `ClassificationLabelReader.KnownCaseNames` too). Every class except `OtherSecurity` must declare a family; derivatives use `ListedDerivative` (exchange-traded, booked in contracts) or `OtcDerivative` (bilateral). |
| `Domain/SecurityKindPersistence.fs` | The kind's persistence arms, including the issue-date arm. |
| `Domain/SecurityMasterCommands.fs` | The kind's command invariants (`validateKindInvariants`), each with a stable error code. |
| `Domain/SecurityMasterLegacyUpgrade.fs` | The kind's arm in the legacy-upgrade match (`termsFromKind`), so a replayed record keeps its terms. |
| `Interop.SecurityMaster.fs` | Rate-unit arms when the class has rate terms. The flat-writer arm is generated (section 0); only a class without a codec binding, such as `CustomAsset`, keeps a hand-written writer arm. |
| `Domain/SecurityEconomicDefinition.fs`, `Domain/SecurityTermModules.fs` | Only when the class needs a term module the existing modules do not cover. |

A missing match arm is an incomplete-match warning (FS0025), not a build error, so read the F#
build warnings for each file above. Run
`dotnet test tests/Meridian.FSharp.Tests -c Release /p:EnableWindowsTargeting=true` after this step.

## 2. C# contracts (`src/Meridian.Contracts/SecurityMaster/`)

| File | What to add |
| --- | --- |
| `SecurityAssetClassDeclarations.cs` | The declaration row (section 0). It generates the `SecurityAssetClassNames` constant in `SecurityAssetClassCatalog.cs`; the catalog composes its descriptors from the class modules and holds no per-class table. |
| `AssetModules/<Class>AssetModule.cs` | The class's `SecurityAssetClassModule`, with `AssetClass` set from the constant. `Descriptor`: asset pack ids, lot unit, cash-flow behaviour, `ProjectionKind`, preferred identifier kinds, Asset Operations capabilities, aliases, accounting class, `SupportsProfileBackedTerms`, `ClassificationLabels` and, for a promotion target, `ReclassifyingProfileIds`. |
| `AssetModules/<Class>AssetModule.cs` (terms) | `Fields`: the class's terms. Declaration order is the required-field refusal order on read. A field added after version 1 needs `.Since(n)` and, when required, `ReadsAbsentAs(...)`. `ElementShapes`: the fields of each nested array or object term. `RateFields`: the unit, range and readers of each rate term. `CodecBinding`: the flat codec bindings for the class's members (set `ReadsResolvedTerms` when the class reads profile-resolved terms), and `EconomicFlattenings`: the key renames its economic-terms history carries. |
| `SecurityAssetClassModules.cs` | The module's `Create()` call in `All`, in catalog order. Give the module the next free `SchemaOrder`, `CodecOrder`, `EconomicFlatteningOrder` and nested `ElementShapes` orders; these keep the existing registry enumeration order and never renumber. Composition refuses a duplicate class, order or element path at type initialization. |
| `ClassificationLabelReader.cs`, `SecurityAssetPackRegistry*.cs` | The classification label and the pack's readiness specification. |
| `AssetModules/<Class>AssetModule.cs` (lot unit) | The descriptor's `LotUnit` also governs ledger postings: only a `FaceValue` class may be booked with a `Face` quantity basis (`LotQuantityBasisRules`, enforced by the acquisition reference authority). |
| `InstrumentTypeDescriptorCatalog.cs` | When an instrument type maps to the class, its family and sub-type labels must equal the F# table's, or be listed in `DomainLabelExceptions` / `ApproximateDomainLabelMappings`. |

## 3. Application codec and validation (`src/Meridian.Application/SecurityMaster/`)

| File | What to add |
| --- | --- |
| `SecurityMasterMapping.GeneratedDecode.cs` | Generated from the class's codec binding, including its decoder contribution; regenerate it with `SecurityFlatCodecGenerationTests` rather than editing it. `SecurityMasterMapping.AssetPackCodecs.cs` composes the contributions and refuses a catalog class without exactly one decoder, so add a handwritten contribution there only for a class with no generated binding. |
| `Validation/Modules/<Class>AssetValidationModule.cs` | The class's semantic rules, as a `SecurityAssetValidationContribution`. Schema rules are generated from the schema. |
| `Validation/Modules/SecurityAssetValidationModules.cs` | The contribution in `All`. Composition refuses a missing, duplicate or mismatched class. |

## 4. Storage (`src/Meridian.Storage/SecurityMaster/`)

| File | What to add |
| --- | --- |
| `AssetPacks/<Class>StorageModule.cs` | The class's `SecurityTermsStorageContribution`. A declarative class supplies its `SecurityTermsProjectionDescriptor`: table, columns, child and satellite tables. `SecurityTermsProjectionRegistry.cs` writes the projection and `RegistryProjectionReadService.cs` reads it; no hand-written writer or reader is needed. |
| `AssetPacks/SecurityTermsStorageModules.cs` | The contribution in `All`. Composition refuses a catalog class without a contribution, or one whose disposition differs from the catalog's `ProjectionKind`. |
| `Migrations/<ordinal>_<slug>.sql` | The projection table. Scaffold the ordinal with `python build/scripts/schema-control.py new-migration --migration-set security-master --name <slug>`, never reuse a retired ordinal, and never edit an applied migration. See [PostgreSQL schema control](README.md#postgresql-schema-control). |

Regenerate the schema-control outputs (`database/manifest/**`, `docs/generated/database/**`) as the
schema-control guide describes.

## 5. Fixtures (`tests/fixtures/security-master/`)

| Fixture | What to add |
| --- | --- |
| `terms-versions/<Class>.json` | The class's terms-version manifest. |
| `terms-golden/security-terms-write-golden.json` | The class's write golden. A mismatch writes a `.received.json` file next to it; review it before you replace the golden. |
| `replay-corpus/` | A replay case when the class has a legacy or economic-terms history. |
| `src/Meridian.Ui/dashboard/src/test/fixtures/security-asset-term-form-parity.json` | The browser term-form parity row. |

### Run one economic example per family

Contracts and developer tooling maintain [the economic examples](../../tests/fixtures/security-master/economic-examples.json)
and [their executable checks](../../tests/Meridian.Tests/SecurityMaster/SecurityEconomicExampleTests.cs).
Start with the closest row below. Each case creates a USD security effective 1 January 2026,
checks the generated flat writer and PostgreSQL maturity column, then submits and approves a
one-year extension to 1 January 2028. The publication handler merges the edit. Read both versions
at their event timestamps after publication to catch accidental use of the current projection.
Pin the stamp required by the populated fields. For example, this floating bond writes version 1
even though the class supports version 5.

| Example | First interest after extension | Principal returned | Expected refusal |
| --- | ---: | ---: | --- |
| Fixed-rate CD at 5%, ACT/365, payable at maturity | 1,000 | 10,000 | Missing rate unit |
| Quarterly floating bond at SOFR + 100 bp | 100 | 10,000 | No curve or retained fixing |
| Direct loan at 6%, annual, per 100 units | 6 | 100 | Missing rate unit |
| Quarterly swap receiving 5% and paying SOFR + 100 bp | 25 net | 0 | Mixed currencies without FX conversion |

The calculation uses the recorded amendment and a flat 3% SOFR curve as of 31 December 2025.
The loan has no retained face amount. Its normalized schedule supports analysis and remains
blocked for posting. Refusal cases change one input in memory and require an empty schedule.

With Docker available, run the examples and the generation checks together without the
regeneration variable from section 0.

```bash
dotnet test tests/Meridian.Tests -c Release /p:EnableWindowsTargeting=true --filter "FullyQualifiedName~SecurityEconomicExampleTests|FullyQualifiedName~SecurityClassPlumbingGenerationTests|FullyQualifiedName~SecurityFlatCodecGenerationTests" --logger "console;verbosity=detailed"
```

Track the elapsed milliseconds at the first failing stage and the number of hand-authored terms
documents. The timer starts inside each case, excluding build and database setup. The baseline
is four documents for four examples. Keep one input and a few expected amounts per case.
Use the generated class constants and codecs, the registry reader and the production calculator.
If a new row needs a schedule language, rate formula or a second copy of the terms, put that
coverage in the engine tests instead.

## 6. A promotion target for a CustomAsset profile

When the class is where a governed profile's records should live:

- Declare the profile id in the class's `ReclassifyingProfileIds`. A profile id belongs to one
  class; a second claim fails at type initialization.
- Set `SupportsProfileBackedTerms: true` and give the class a registry descriptor.
  `CustomAssetPromotionRoundTripTests.EveryReclassifyingProfile_TargetsAProfileBackedClassWithARegistryProjection`
  fails otherwise.
- Records already pinned to the profile stay `CustomAsset` until an operator promotes them. A write
  without a terms patch keeps the stored `CustomAsset` class. Any write that carries the pinned
  envelope (including an approved field edit or a term-block patch) promotes the record, so repair
  and promotion are one amendment. Operators use the
  [CustomAsset promotion runbook](../operators/security-master-custom-asset-promotion.md).

## 7. Tests that check the list

Run these after the change:

```bash
dotnet test tests/Meridian.Tests -c Release /p:EnableWindowsTargeting=true --filter "FullyQualifiedName~SecurityClassPlumbingGenerationTests|FullyQualifiedName~SecurityFlatCodecGenerationTests|FullyQualifiedName~SecurityAssetClassOperationalWiringTests|FullyQualifiedName~SecurityAssetClassRegistryCoverageTests|FullyQualifiedName~SecurityAssetClassSurfaceParityTests|FullyQualifiedName~SecurityAssetClassCatalogTests|FullyQualifiedName~SecurityAssetClassFactParityTests|FullyQualifiedName~InstrumentTypeDescriptor|FullyQualifiedName~SecurityTermsProjectionRegistryTests|FullyQualifiedName~SecurityAssetTermsSchema|FullyQualifiedName~SecurityMasterRequiredReadOrderTests|FullyQualifiedName~SecurityAssetClassTermsHistoryTests|FullyQualifiedName~SecurityTermsWriteGoldenTests|FullyQualifiedName~SecurityAssetClassLiteralRatchetTests|FullyQualifiedName~CustomAssetPromotion"
dotnet test tests/Meridian.FSharp.Tests -c Release /p:EnableWindowsTargeting=true
npm --prefix src/Meridian.Ui/dashboard run test
```

The PostgreSQL goldens (`RegistryMigratedProjectionGoldenTests`, `ProjectionFanOutPostgresTests`)
are in the `Integration` category. Run them against Docker locally or through the manual
`targeted-test.yml` workflow with `mode=dotnet-filtered`.
