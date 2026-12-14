# Meridian Design System — Getting Started

**Status:** active contributor guide · **Reviewed:** 2026-12-10

Start by choosing the surface you are working on. The exported design-system
package, its Design Component examples, and Meridian's native browser workstation
have different loading and integration paths.

| Your task | Start here | What it demonstrates |
| --- | --- | --- |
| Inspect the package's components and visual references | [Local package preview](#local-package-preview) | The exported browser bundle, synthetic specimens, and design references |
| Copy a reference composition into a prototype | [Design Component templates](#design-component-templates) | Host-dependent examples with fixture state and shared helpers |
| Change a real Meridian browser screen | [Native Meridian workstation](#native-meridian-workstation) | The application's TypeScript adapters, routing, contracts, and maintained integration checks |
| Build another React consumer | [Use the browser bundle](#use-the-browser-bundle) | Components exposed through the documented namespace using one React instance |

The package implements **Programmed Institutionalism**: paper, plate, and well
surfaces; fine rules; graphite primary actions; a terracotta brand/scenario
signal; separate blue focus and selection; IBM Plex Sans and IBM Plex Mono.
Use the [visual foundations](../guidelines/VISUAL_FOUNDATIONS.md) and
[token reference](../guidelines/TOKEN_REFERENCE.md) for the detailed rules.

## Release identity and current inventory

[`release.json`](../release.json) owns the declared version and channel.
[`METRICS.md`](METRICS.md) and the generated sections of the
[package README](../README.md) report the current source census. Use
[`_ds_manifest.json`](../_ds_manifest.json) for public exports, specimen cards,
and supported template entry points, and [`api/families.json`](../api/families.json)
for per-export maturity.

The declared stable release and its historical QA do not certify every later
working-tree change or a consuming application. Read [Upgrading](UPGRADING.md),
[local patches](LOCAL_PATCHES.md), and the [export handoff](EXPORT_4_3_0.md) before
replacing an existing package. A `4_4` guide filename does not declare a new release.

## Local package preview

From the repository root, use the Node version selected by `.nvmrc` (which also
satisfies this package's `engines.node` requirement), npm, and Python 3:

```bash
cd "Meridian Design System"
npm ci
npm run build:check
python3 -m http.server 8010 --bind 127.0.0.1
```

For a standalone archive, start in its extracted package directory and use the
Node requirement in its `package.json`; the enclosing repository and `.nvmrc`
are not part of that export.

Open these paths on the local server:

| URL | Purpose |
| --- | --- |
| `http://127.0.0.1:8010/tests/smoke.html` | Ordinary HTML smoke page using the checked-in preview runtime and component bundle |
| `http://127.0.0.1:8010/tests/gallery.html` | Search and filter the manifest-backed specimen catalogue, then open a selected preview |
| `http://127.0.0.1:8010/preview/index.html` | Visual reference pages and workbench examples |

Serve over HTTP so relative imports and fetches resolve consistently. The smoke
page's React, ReactDOM, JSX compiler, and component bundle are local assets. Its
automatic mounts use broad synthetic props and include explicit skips; opening
it is not a full component, interaction, or accessibility test. Some gallery
specimens retain external peer-script or Design Component host requirements.
A loaded preview is not a passing conformance result.

`build:check` verifies the generated runtime against its recorded inputs; it does
not update it. After an intentional source change, follow
[Contributing](../CONTRIBUTING.md) and rebuild with `npm run build`. Do not edit
`_ds_bundle.js` or build provenance by hand. Verification commands and evidence
scopes are listed in [tests/README.md](../tests/README.md).

## Use the browser bundle

This is a private source/browser-export package, not a documented npm-registry
installation. The public runtime is `window.MeridianDesignSystem_205d17`; a
component's source file existing on disk does not make it a public export.

For a standalone example, save an HTML file at the package root and serve it as
above. This example uses the package's **preview** React runtime and has no
backend or persisted state:

```html
<!doctype html>
<html lang="en" data-theme="light">
  <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <title>Meridian component example</title>
    <link rel="stylesheet" href="./styles.css" />
  </head>
  <body>
    <main id="example"></main>
    <script src="./_preview_runtime.js"></script>
    <script src="./_ds_bundle.js"></script>
    <script>
      const { Button } = window.MeridianDesignSystem_205d17;
      const root = ReactDOM.createRoot(document.getElementById("example"));
      function Example() {
        const [count, setCount] = React.useState(0);
        return React.createElement(
          Button,
          { onClick: () => setCount((value) => value + 1) },
          `Local example: ${count}`,
        );
      }
      root.render(React.createElement(Example));
    </script>
  </body>
</html>
```

An existing React application supplies its own React instance. Expose that
instance as `window.React` **before** loading `_ds_bundle.js`, then mount the
exported components with the application's renderer. Do not also load
`_preview_runtime.js`; a second React instance can break hooks and context.
An application build must arrange that loading order explicitly; importing a
component name from an assumed `@meridian/...` package path does not establish it.

Keep `styles.css`, its imported token stylesheets, and referenced fonts together.
`styles.css` loads the token/reset/theme/print layer. Component implementations
inject their own scoped CSS when used; there is no separate global component
stylesheet import to add. The package fonts are local TTF files with OFL notices
under `assets/fonts/`.

## Design Component templates

Use [templates/README.md](../templates/README.md) for anatomy and
[the domain-example index](../templates/PRODUCTION_SCREENS.md) for the closest
composition. `dashboard-workstation` is a useful operator overview;
`blank-workstation` supplies a minimal shell; `analytical-workbench` illustrates
analysis and evidence; `books-loop` demonstrates a scoped synthetic accounting
journey.

The `.dc.html` entries use `x-dc`/`x-import` and require the **Design Component host
and its JSX runtime**. Open and edit those entries in that host. Opening the same
file in an ordinary browser does not supply its editing or execution environment.
Use the ordinary HTML preview path above when that host is unavailable.

When extracting a template:

1. Select a supported entry from `_ds_manifest.json` and copy its folder.
2. Preserve its imports and shared helper dependencies. A folder is not necessarily
   self-contained: templates share `templates/_scaffold/`, and the strategy examples
   also use `templates/_strategy-executor/`.
3. Preserve the generated `ds-base.js` and `support.js` relationship with those
   helpers. In this repository, change the owning scaffold and run its maintained
   synchronizer instead of patching individual generated copies.
4. Adapt the reference composition to your consumer and verify loading, keyboard
   interaction, state transitions, and scope continuity in that environment.

The examples' transports, books, operators, strategy stores, and receipts are
fixture implementations. A working example does not establish authentication,
durable posting, provider connectivity, or execution authority in Meridian.

## Native Meridian workstation

For production browser work, start in
[`src/Meridian.Ui/dashboard`](../../src/Meridian.Ui/dashboard/README.md#design-system-development).
The native app uses its own TypeScript components, state, and shared API contracts.
It adapts package references rather than importing the package's JSX files,
preview React runtime, or runtime-injected component CSS.

The maintained bridge is documented in the dashboard's
[design-system integration section](../../src/Meridian.Ui/dashboard/README.md#meridian-design-system-430-integration):

- `src/components/ui/` and `src/design-system/` own native adapters and shared patterns.
- `scripts/sync-design-system-assets.mjs` projects brand assets, icons, fonts, and
  notices; `src/design-system/assets.ts` is the typed asset entry point.
- `src/styles/index.css` and design-system contract tests preserve the native token
  mapping. Some Tailwind tokens hold HSL channels, so package CSS examples are not
  automatically interchangeable with native CSS.

From the repository root, install the documented dependencies and run:

```bash
npm ci
npm --prefix "Meridian Design System" ci
npm --prefix src/Meridian.Ui/dashboard ci
npm run check:design-system
npm run dev:fixtures
```

Open `http://127.0.0.1:5173/workstation/__design-system` for the native component
workbench. It is exposed only in fixture-only Vite development, uses synthetic
records, and makes no backend requests. Production and backend-connected
development do not expose that route. Its URL carries appearance, density, and
example states without writing operator preferences.

Run `npm run check:design-system:browser` from the repository root for the
maintained browser smoke profile; consult its `--help` for URL/server and evidence
options. `check:design-system` itself does not start a browser. Follow the
[browser development guide](../../docs/engineering/web-development.md) for the
backend-connected workflow.

WPF is a separate, active application lane with native resources and Windows
validation. Neither a package check nor a browser check proves WPF parity.

## Choose components from their contracts

Use the [API reference card](COMPONENT_API_REFERENCE.card.html) for discovery,
then inspect the relevant `.d.ts`, `.prompt.md`, and specimen. Counts belong in
the generated census, not in copied category lists.

| Need | Starting point |
| --- | --- |
| Inputs, dialogs, layout, civil dates, formatting | `components/core/` |
| Row-record tables, selection, loading/empty/error surfaces | `components/data/`; prefer `DataGrid` for new row tables |
| Amounts, journals, tie-outs, period and account evidence | `components/accounting/` |
| Analytical figures, series, charts, and data alternatives | `components/charts/` |
| Orders, fills, market depth, option-chain presentation | `components/trading/` |
| Conditions, provenance, actions, readiness, attestation | `components/operations/` |
| Evidence and consequence composition | `components/decision/` |
| Workspace context, shell, navigation, return paths | `components/shell/` |

The following are JSX snippets for a consumer that already has React and the
named namespace exports available. JSX requires the consumer's compiler; it is
not executable inside an ordinary uncompiled HTML `<script>`.

```jsx
const { Input, Combobox, DataGrid } = window.MeridianDesignSystem_205d17;
```

### Forms: match the callback contract

`Input` forwards a native change event. `Combobox` calls back with the selected
value, or `undefined` when cleared:

```jsx
function FilterExample() {
  const [query, setQuery] = React.useState("");
  const [account, setAccount] = React.useState(undefined);
  return (
    <>
      <Input label="Search records" value={query}
        onChange={(event) => setQuery(event.target.value)} />
      <Combobox label="Account" options={[
        { value: "cash", label: "Cash — synthetic example" },
        { value: "income", label: "Income — synthetic example" },
      ]} value={account} onChange={setAccount} clearable />
    </>
  );
}
```

Use each field's supported label/error props so the control receives the correct
accessible name and error relationship. Posting and approval examples require
their owning application services; a form button does not supply that authority.

### Tables: choose one owner for sorting

For grid-owned sorting, pass `sortable` and a stable row key:

```jsx
<DataGrid
  label="Synthetic instrument list"
  caption="Example records; no live market observations"
  rowKey="id"
  columns={[
    { key: "symbol", label: "Symbol" },
    { key: "description", label: "Description" },
  ]}
  rows={[
    { id: "example-a", symbol: "EX-A", description: "Synthetic instrument A" },
    { id: "example-b", symbol: "EX-B", description: "Synthetic instrument B" },
  ]}
  sortable
/>
```

For screen-owned sorting, use `sortKey`, `sortDir`, and `onSort` **and pass rows
already ordered**. In that mode the grid renders indicators and callbacks; it
does not reorder the records. `DataGrid` is a row-record table; `WorksheetGrid`
has a separate cell-addressable editing contract. See
[the tabular contract](../guidelines/TABULAR_CONTRACT.md).

### State, financial values, and source time

`DataStateSwitch` accepts `loading`, `empty`, `error`, and `ready`. Use
`DataCondition`, `ValueEnvelope`, and continuity patterns for field-level
missing, stale, restricted, estimated, and other evidence conditions; these are
not additional `DataStateSwitch` enum values.

Preserve unit, currency, basis, scope, and the source's observation time. A null
amount is not a measured zero. `AmountCell` owns package amount presentation;
`ValueEnvelope` carries condition, authority, evidence, and clocks. Keep
authoritative financial calculations and permissions in the consuming service.

For feed presentation, `FreshnessIndicator` accepts the declared `status`,
`source`, and `lastSeen` (`Date`, epoch milliseconds, or ISO string). The caller
must supply the appropriate observation timestamp and determine freshness;
receiving a response now does not make its underlying observation current.

See [value envelopes](../guidelines/VALUE_ENVELOPE.md),
[time semantics](../guidelines/TIME_SEMANTICS.md), and
[action semantics](../guidelines/ACTION_SEMANTICS.md) before adding financial or
consequential workflows.

## Styling, tokens, and density

Consume semantic tokens such as `--bg-light`, `--text-primary`, and `--border`.
Use `--font-body` for prose and `--font-data`/`--font-mono` for figures and identifiers.
Base spacing tokens include `--space-xs: 4px`, `--space-md: 12px`, and
`--space-lg: 16px`; density-adjusted layout uses the corresponding theme and panel
roles. See [the token files](../tokens/README.md) for their owners.

```html
<section style="background: var(--bg-light); border: 1px solid var(--border); padding: var(--pad-panel);">
  <h2 style="color: var(--text-primary); font-family: var(--font-body);">Record details</h2>
</section>
```

Appearance and density are independent controls:

| Concern | Package control | Meaning |
| --- | --- | --- |
| Appearance | No `data-theme` on `<html>` | Follow the OS color-scheme preference |
| Appearance | `<html data-theme="light">` or `"dark"` | Explicit light or dark mode |
| Density | `<body data-theme-density="terminal">` | Terminal, 26px base rows |
| Density | `<body data-theme-density="compact">` | Dense, 28px base rows |
| Density | Omit `data-theme-density` | Standard, 36px base rows |
| Density | `<body data-theme-density="spacious">` | Review, 44px base rows |

These DOM values differ from the explicit `DataGrid` prop values:
`density="terminal" | "dense" | "standard" | "review"`. Omit the prop to inherit
the theme row-height token. `DensityToggle` uses `terminal`, `compact`, `default`,
and `spacious`; its default target is `document.body`.

For white-label appearance, use the supported `data-brand` presets or override
the documented Tier 1 `--theme-*` inputs, including both light and dark accent
families. Do not redefine focus, financial status, and brand to mean the same
thing. Check light, dark, forced-light, keyboard focus, and contrast after a
theme change; see [the token reference](../guidelines/TOKEN_REFERENCE.md).

## Troubleshooting and next steps

| Symptom | Check |
| --- | --- |
| Namespace or components are missing | React loads before `_ds_bundle.js`; requested names are in `_ds_manifest.json`; the HTTP paths return JavaScript |
| Invalid hook call or mismatched context | The consumer and bundle use the same React instance; no preview runtime was added to an existing app |
| `.dc.html` renders incomplete markup | The Design Component host/runtime is present; otherwise use the standard HTML preview path |
| Missing styles or fonts | Preserve the full `styles.css` import closure and font paths; inspect failed network requests |
| Density does not change | Put the package density attribute on `<body>`; remove an explicit grid density if inheritance is intended |
| Sorting indicators change but rows do not | In controlled sorting, reorder rows in the screen before passing them back |
| A specimen loads but a workflow is unproven | Run the appropriate component/browser/consumer checks and report their actual scope |

Continue with [Contributing](../CONTRIBUTING.md), [Architecture](ARCHITECTURE.md),
[component patterns](../guidelines/PATTERNS.md), and
[accessibility guidance](../guidelines/ACCESSIBILITY.md). Test the affected
keyboard, focus, failure, and recovery paths at workstation and smaller-laptop
sizes. Existing historical QA remains evidence for its named revision and
environment, not a new validation result.
