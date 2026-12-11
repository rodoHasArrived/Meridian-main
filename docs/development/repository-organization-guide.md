# Repository Organization Guide

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-11
**Audience:** Developers, contributors, and maintainers

Use this guide to place new work alongside the code and documentation that own its behavior.

---

## Table of Contents

- [Project Structure Principles](#project-structure-principles)
- [Directory Organization](#directory-organization)
- [File Naming Conventions](#file-naming-conventions)
- [Project Boundaries and Dependencies](#project-boundaries-and-dependencies)
- [Code Organization Patterns](#code-organization-patterns)
- [Documentation Organization](#documentation-organization)
- [Test Organization](#test-organization)
- [Asset Management](#asset-management)
- [Common Pitfalls and Solutions](#common-pitfalls-and-solutions)
- [Quick Reference](#quick-reference)

---

## Project Structure Principles

### Core Principles

1. **Clear Boundaries** — Each project has a well-defined responsibility and owns specific types
2. **Minimal Dependencies** — Projects only reference what they absolutely need
3. **Dependency Direction** — Follow the [layer boundary rules](../architecture/layer-boundaries.md) and architecture tests; project references alone do not authorize new coupling
4. **No Circular Dependencies** — If project A references B, B cannot reference A
5. **Shared contracts** — Share a DTO or interface at its existing contract boundary. Keep domain behavior with its owning module.

### Architectural Layers

Use the maintained [layer boundary rules](../architecture/layer-boundaries.md) for dependency
direction and [source registry](../source/README.md) for module ownership. Business behavior belongs
in shared application/domain/service layers before browser or WPF presentation consumes it. Keep
both workstation lanes on the shared contract and read-model seams described by
[Engineering](../engineering/README.md#architecture-and-module-boundaries).

---

## Directory Organization

### Root Directory Structure

Use [Project Structure](../architecture/project-structure.md) to locate source, tests, deployment,
tooling, documentation, and generated output. Each area has its own placement and retention rules.

### Source Projects Organization (`src/`)

Find the module in the [source registry](../source/README.md) and open its registered source
README for responsibilities, consumers, validation, and TODOs. Check its project file before
introducing a dependency.

### Standard Project Internal Structure

Each project should organize code into these folders:

```
ProjectName/
├── Commands/         # Command handlers (if applicable)
├── Config/           # Configuration models
├── Contracts/        # Interfaces local to this project
├── Events/           # Event types and publishers
├── Exceptions/       # Project-specific exceptions
├── Extensions/       # Extension methods
├── Models/           # Data models
├── Services/         # Service implementations
├── Utilities/        # Helper classes
└── [FeatureFolders]  # Feature-specific folders (e.g., Backfill/, Monitoring/)
```

**Guideline:** Organize by feature when features are substantial (>5 files), otherwise organize by type.

---

## File Naming Conventions

### General Rules

1. **Use PascalCase** for all C# file names: `MyClass.cs`, `IMyInterface.cs`
2. **One class per file** (with exceptions for small nested types)
3. **File name matches primary type name**: `ConfigurationService.cs` contains `ConfigurationService` class
4. **Interface files**: Prefix with `I` — `IDataSource.cs` contains `IDataSource` interface
5. **Test files**: Match source file name with `Tests` suffix — `ConfigService.cs` → `ConfigServiceTests.cs`

### Specific Conventions

| Type | Convention | Example |
|------|------------|---------|
| **Service** | `{Name}Service.cs` | `ConfigurationService.cs` |
| **Interface** | `I{Name}.cs` | `IStorageSink.cs` |
| **Abstract Base** | `{Name}Base.cs` or `Abstract{Name}.cs` | `WebSocketProviderBase.cs` |
| **DTO** | `{Name}Dto.cs` or in `Models/` | `AppConfigDto.cs` |
| **Exception** | `{Name}Exception.cs` | `ConfigurationException.cs` |
| **Extension** | `{Type}Extensions.cs` | `JsonElementExtensions.cs` |
| **Constants** | `{Domain}Constants.cs` | `PipelinePolicyConstants.cs` |
| **Factory** | `{Name}Factory.cs` | `ProviderFactory.cs` |
| **Test** | `{Name}Tests.cs` | `ConfigServiceTests.cs` |

### Special Cases

- **Endpoints**: `{Feature}Endpoints.cs` (e.g., `ConfigEndpoints.cs`, `BackfillEndpoints.cs`)
- **Models shared across concerns**: Place in `Models/` with descriptive names (e.g., `BackfillDisplayModels.cs`)
- **Large feature groups**: Use folder + descriptive names (e.g., `Monitoring/DataQuality/GapAnalyzer.cs`)

---

## Project Boundaries and Dependencies

### Allowed Dependencies

The [layer boundary rules](../architecture/layer-boundaries.md) and covered architecture tests own
the allowed directions. Inspect the affected `.csproj`/`.fsproj` and nearest source README for the
actual direct references before adding one; this supporting guide does not maintain a second
allowlist. For example, the shared UI projects contain more dependencies than their names alone
suggest, and they must not be treated as interchangeable layers.

### Forbidden Dependencies

Never introduce a circular project reference or make shared contracts depend on a consuming
application/UI project. Check a proposed dependency against the current layer rules and tests;
a folder name or the historical map in an old guide is not an exception to those boundaries.

### Type Ownership Rules

Put behavior in the module that already owns the operation. Keep wire DTOs beside their existing
contracts and mapping at the boundary that consumes them. The [module map](../architecture/module-map.md)
and the nearest source README identify the relevant financial, provider, or application owner.

---

## Code Organization Patterns

### Service Organization

**Pattern 1: Small services (1-3 services in domain)**
```
ProjectName/
└── Services/
    ├── ConfigService.cs
    ├── ValidationService.cs
    └── IValidationService.cs
```

**Pattern 2: Large service domains (5+ services)**
```
ProjectName/
└── ServiceDomain/
    ├── Core/
    │   ├── ServiceOrchestrator.cs
    │   └── IServiceOrchestrator.cs
    ├── Validators/
    │   ├── SchemaValidator.cs
    │   └── DataValidator.cs
    └── Utilities/
        └── ServiceHelpers.cs
```

### Provider Organization

Concrete adapters live in provider-family folders. Use the [provider implementation guide](provider-implementation.md)
to choose between a declarative connector and a custom adapter and to find the required runtime
registration and tests.

### Endpoint Organization

For a shared workstation endpoint, find a neighboring route in
[the shared endpoint modules](../../src/Meridian.Ui.Shared/Endpoints/) and trace its
[host registration](../../src/Meridian.Ui.Shared/Endpoints/UiEndpoints.cs).
For example, [configuration endpoints](../../src/Meridian.Ui.Shared/Endpoints/ConfigEndpoints.cs)
apply read permissions to the group and additional authorization to mutations.

---

## Documentation Organization

### Documentation Structure

Choose the audience and owning lane using the [Documentation Ownership Contract](../documentation-ownership.md).
For historical material, apply the [retired material policy](../README.md#retired-material-policy).
The [contribution guide](documentation-contribution-guide.md) explains lifecycle labels and evidence dates.

### Documentation Naming Conventions

| Type | Convention | Example |
|------|------------|---------|
| **ADR** | `NNN-descriptive-title.md` | `001-provider-abstraction.md` |
| **Guide** | `{topic}-guide.md` | `deployment-guide.md` |
| **Reference** | `{topic}-reference.md` | `api-reference.md` |
| **Setup/How-to** | `{provider}-setup.md` | `alpaca-setup.md` |
| **Generated status** | Preserve generator-owned names | `docs/roadmap/generated/ROADMAP_SUMMARY.md` |
| **Analysis** | `{topic}-analysis.md` | `duplicate-code-analysis.md` |

### When to Create New Documentation

Extend the guide, registry input, or ADR that owns the subject. For a new document, use the
[contribution guide](documentation-contribution-guide.md) to select its audience, purpose, and location.

---

## Test Organization

### Test Project Structure

Find the nearest tests for the changed behavior in the [test projects](../../tests/).
Shared UI services have platform-neutral coverage in `Meridian.Ui.Tests`. WPF bindings and desktop
host integration belong in `Meridian.Wpf.Tests`. Use [Engineering](../engineering/README.md)
to select the affected validation lane.

### Test File Naming

**Rule:** Test file mirrors source file with `Tests` suffix

```
Source:  src/ProjectName/Services/ConfigService.cs
Test:    tests/ProjectName.Tests/Services/ConfigServiceTests.cs
```

### Test Organization Patterns

**Option 1: Flat structure (simple services)**
```csharp
public class ConfigServiceTests
{
    [Fact]
    public void LoadConfig_ValidFile_ReturnsConfig() { }

    [Fact]
    public void LoadConfig_InvalidFile_ThrowsException() { }
}
```

**Option 2: Nested classes (complex services)**
```csharp
public class ConfigServiceTests
{
    public class LoadConfig
    {
        [Fact]
        public void ValidFile_ReturnsConfig() { }

        [Fact]
        public void InvalidFile_ThrowsException() { }
    }

    public class SaveConfig
    {
        [Fact]
        public void ValidConfig_SavesSuccessfully() { }
    }
}
```

---

## Asset Management

### Static Assets

```
src/ProjectName/
└── wwwroot/                    # Web assets (for web projects)
    ├── static/
    │   ├── css/
    │   ├── js/
    │   └── images/
    └── templates/              # HTML templates
```

### Desktop Assets

```
src/Meridian.Wpf/
├── Assets/
│   ├── Icons/                  # Icon files
│   ├── Images/                 # Image resources
│   └── Source/                 # Source files for generated assets
└── Styles/
    ├── AppStyles.xaml
    └── IconResources.xaml
```

### Build Artifacts

**Never commit these to git:**
- `bin/`
- `obj/`
- `*.user`
- `build-output.log`
- Node modules (`node_modules/`)
- Python virtual environments (`.venv/`, `venv/`)

**Ensure `.gitignore` covers all build artifacts.**

---

## Common Pitfalls and Solutions

### Pitfall 1: Duplicate Interface Definitions

❌ **Problem:** Same interface defined in multiple projects
```
Wpf/Services/IConfigService.cs
Ui.Services/Contracts/IConfigService.cs
```

✅ **Solution:** Keep one canonical definition in shared location
```
Ui.Services/Contracts/IConfigService.cs  (✓ canonical)
Delete from Wpf, update using directives
```

### Pitfall 2: Ambiguous Class Names

❌ **Problem:** Same class name in different namespaces
```
Application.Http.ConfigStore
Ui.Shared.Services.ConfigStore
```

✅ **Solution:** Use distinct, role-specific names
```
Application.Http.ConfigStore              → InMemoryConfigStore
Ui.Shared.Services.ConfigStore            → UiConfigStore
```

### Pitfall 3: Wrong Project References

❌ **Problem:** Core references Application (circular dependency)
```csharp
// In Core/Utilities/Helper.cs
using Meridian.Application.Services; // ❌ Forbidden!
```

✅ **Solution:** Restore the dependency direction

Identify the behavior's owner in the [source registry](../source/README.md). Move application
orchestration back to Application and keep cross-layer contracts free of application dependencies.

### Pitfall 4: Mixed Concerns in Single File

❌ **Problem:** 3,000-line file with multiple responsibilities
```csharp
// UiServer.cs contains:
// - Server configuration
// - All HTTP endpoints
// - HTML rendering
// - Authentication logic
```

✅ **Solution:** Split by concern
```
UiServer.cs                  → Server configuration only
Endpoints/ConfigEndpoints.cs → Config API
Endpoints/StatusEndpoints.cs → Status API
Rendering/HtmlRenderer.cs    → HTML generation
Auth/ApiKeyMiddleware.cs     → Authentication
```

### Pitfall 5: Test-Source Structure Mismatch

❌ **Problem:** Tests not organized to mirror source
```
Source: src/Application/Services/ConfigService.cs
Test:   tests/Meridian.Tests/ConfigTests.cs  ❌
```

✅ **Solution:** Mirror source structure exactly
```
Source: src/Application/Services/ConfigService.cs
Test:   tests/Meridian.Tests/Application/Services/ConfigServiceTests.cs  ✓
```

---

## Quick Reference

### New Code Checklist

When adding new code, ask these questions:

- [ ] Does the file name match the primary type name?
- [ ] Is the file in the correct project (respecting layer boundaries)?
- [ ] Does the project reference list match dependency rules?
- [ ] Do consumers use the existing contract owner?
- [ ] Is there a matching test file in the test project?
- [ ] Does the test file location mirror the source file?
- [ ] Are namespace and folder structure aligned?
- [ ] Is documentation updated if adding public API?
- [ ] Are there no circular dependencies introduced?

### Where Should This Code Go?

Use the [source registry](../source/README.md) to find the owner, then follow its conventions for
types, folders, and tests. For dependency direction, consult the [layer rules](../architecture/layer-boundaries.md).

### Adding a New Provider

Follow the [provider implementation guide](provider-implementation.md) for capability contracts,
registration, configuration, and validation. Update the provider family's
[adapter readiness entry](../source/data/adapter-readiness.yml) with its evidence.

### Adding a New Feature

Start from the owning module and its consumers. Update the affected contracts, implementation,
tests, and documentation together. Use the [roadmap registry](../roadmap/README.md) when the
change affects tracked work.

---

## Enforcement

### Manual Checks

Run from the repository root, using the prerequisites in [Engineering](../engineering/README.md#buildtestrun):

```bash
# Review whitespace and the files being committed
git diff --check
git status --short

# Validate documentation placement and navigation
python build/scripts/docs/validate-docs-structure.py --summary
python build/scripts/docs/repair-links.py --summary

# Canonical pre-PR gate, after the focused checks for the touched source area
bash scripts/ci.sh
```

### Automated Checks

[CI/CD ownership](../engineering/ci-cd-optimization.md) identifies the current gate owners.
`Meridian CI` runs the canonical .NET, browser, docs, and workflow lanes; Windows desktop validation
provides the platform-specific proof. See the [workflow guide](../../.github/workflows/README.md)
for triggers and artifacts instead of duplicating its workflow catalog here.

Documentation structure and internal-link validators already exist; extend their checks through the
[documentation tooling guide](documentation-automation.md) rather than creating a competing validator.

The [layer boundary tests](../../tests/Meridian.Tests/Architecture/LayerBoundaryTests.cs) already
use ArchUnitNET. Check their covered assemblies and rules when changing a project dependency.

---

## Getting Help

If you're unsure where code or documentation should go:

1. **Check this guide** — Most questions are answered here
2. **Look for similar code** — Find existing patterns and follow them
3. **Review recent PRs** — See how others have organized similar changes
4. **Ask in discussions** — Open a GitHub discussion for guidance
5. **Consult CLAUDE.md** — AI assistants have repository context

---

## Contributing to This Guide

This guide should evolve as the repository grows. To suggest improvements:

1. Open a GitHub issue with the `documentation` label
2. Describe the ambiguity or gap in guidance
3. Propose a solution or ask for community input
4. Submit a PR updating this guide once consensus is reached

---

*This guide is maintained by the core team and updated with each significant repository reorganization.*

---

## Related Documentation

- **Planning and Cleanup:**
  - [Repository Cleanup Action Plan](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/repository-cleanup-action-plan.md) - Technical debt reduction plan (completed)
  - [Refactor Map](./refactor-map.md) - Safe refactoring procedures
  - [Project Roadmap](../roadmap/README.md) - Project timeline and phases

- **Implementation Guides:**
  - [Provider Implementation Guide](./provider-implementation.md) - Adding data providers
  - [Desktop Platform Improvements archive](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/assessments/desktop-platform-improvements-implementation-guide.md) - Historical desktop development assessment; use current engineering/operator docs for active work
  - [WPF Implementation Notes](./wpf-implementation-notes.md) - WPF architecture

- **Architecture:**
  - [Architecture Overview](../architecture/overview.md) - System architecture
  - [ADR Index](../adr/README.md) - Architectural decisions
  - [Project Boundaries](../architecture/layer-boundaries.md) - Layer dependencies

- **Contributing:**
  - [Documentation Contribution Guide](./documentation-contribution-guide.md) - Contributing to docs
  - [Central Package Management](./central-package-management.md) - NuGet conventions

