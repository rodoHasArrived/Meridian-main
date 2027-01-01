import { useMemo, useState } from "react";
import { Link, useNavigate } from "react-router-dom";
import { ArrowDown, ArrowUp, Filter, Plus, RefreshCw, Search } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { useScreenPaletteActions } from "@/components/meridian/command-palette.actions";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { Callout } from "@/components/ui/callout";
import { FormRow } from "@/components/ui/form";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { fieldNames, fields, filterRows, short, type Field, type Filters, type Row } from "./library-model";
import { openStrategy, type ContextPatch } from "./navigation";
import { Failure, Stamp, State } from "./common";
import { libraryData, type LibraryResult } from "./library-data";
import { useRecord } from "./resource";
import { readOnlyReason, useReadOnly } from "./permissions";

export interface LibraryOptions {
  search: string;
  filters: Filters;
  sort: Field;
  descending: boolean;
  summary: boolean;
}

export const initialOptions: LibraryOptions = { search: "", filters: {}, sort: "activity", descending: true, summary: false };

function rowId(row: Row) {
  return JSON.stringify([row.source, row.strategyId, row.revision]);
}

function strategyLink(row: Row, patch: ContextPatch = {}) {
  return openStrategy({ source: row.source, strategyId: row.strategyId, revision: row.revision }, { selectedRun: row.runId, ...patch });
}

function columns(): DenseDataTableColumn<Row>[] {
  const list: DenseDataTableColumn<Row>[] = [
    { id: "name", label: "Strategy", rowHeader: true, render: row => <>
      <Link className="strategy-link font-semibold" to={strategyLink(row)}>{row.name}</Link>
      <span className="block text-xs text-muted-foreground" title={row.revision}>{row.route} · {short(row.revision)}</span></> },
    { id: "symbols", label: "Instruments", render: row => row.symbols || "Unknown" },
    { id: "lifecycle", label: "Lifecycle", render: row => <State value={row.lifecycle} /> },
    { id: "research", label: "Research", render: row => <>{row.research}
      {row.blockers && <Link className="strategy-link block" to={strategyLink(row, { ...row.review, inspector: "findings" })}>Review findings</Link>}</> },
    { id: "paper", label: "Paper", className: "min-w-24 wrap-normal", render: row => row.paper },
    { id: "live", label: "Live", className: "min-w-24 wrap-normal", render: row => row.live },
    { id: "backtest", label: "Last backtest", render: row => <><Stamp value={row.backtest} />
      {row.result && <Link className="strategy-link block" to={strategyLink(row, row.result)}>Review result</Link>}</> },
    { id: "activity", label: "Last activity", render: row => <Stamp value={row.activity} /> }
  ];
  return list.map(column => ({ ...column, sortable: true }));
}

export function Library({ account, resume, options, update }: {
  account?: string | null;
  resume: () => void;
  options: LibraryOptions;
  update: (options: LibraryOptions) => void;
}) {
  const navigate = useNavigate();
  const readOnly = useReadOnly();
  const { data, loading, error, refresh } = useRecord<LibraryResult>(JSON.stringify([account]), (signal, publish) => libraryData(signal, account, publish));
  const [filterOpen, setFilterOpen] = useState(false);
  const [field, setField] = useState<Field>("route");
  const { search, sort, filters, descending, summary } = options;
  const active = fieldNames.filter(key => filters[key]?.trim());
  const rows = useMemo(() => filterRows(data?.rows ?? [], search, filters, sort, descending), [data, search, filters, sort, descending]);
  function change(patch: Partial<LibraryOptions>) { update({ ...options, ...patch }); }
  function toggleSort(key: Field) { change({ sort: key, descending: key === sort ? !descending : false }); }
  const choices = fieldNames.map(key => <option key={key} value={key}>{fields[key]}</option>);
  useScreenPaletteActions("strategy-library", [
    ...readOnly ? [] : [{ id: "strategy-create", verbLabel: "Create strategy", description: "Start a definition in Builder.", run: () => { void navigate(routes.strategyBuilder); } }],
    ...rows.slice(0, 30).map(row => ({
      id: "strategy-open-" + rowId(row), verbLabel: "Open strategy " + row.name,
      description: row.route + " · " + row.strategyId, run: () => { void navigate(strategyLink(row)); }
    }))
  ]);
  return <section className="strategy-workspace space-y-3" aria-label="Strategy library">
    <div className="strategy-toolbar">
      <div className="mr-auto"><h2 className="text-xl font-semibold">Strategy library</h2>
        <p className="text-sm text-muted-foreground">Saved definitions, designs, engine definitions and up to 500 recent runs.</p></div>
      <Button size="sm" variant="outline" onClick={resume}>Resume investigation</Button>
      <Button size="sm" variant="outline" onClick={refresh} aria-label="Refresh library"><RefreshCw aria-hidden="true" size={16} /></Button>
      {readOnly ? <Button size="sm" disabled disabledReason={readOnlyReason}>Create strategy</Button> :
        <Button size="sm" asChild><Link to={routes.strategyBuilder}><Plus aria-hidden="true" size={16} />Create strategy</Link></Button>}
    </div>
    <div className="strategy-toolbar text-sm">
      <span className="text-muted-foreground">{readOnly ? readOnlyReason : "Author in"}</span>
      <Link className="strategy-link" to={routes.strategyBuilder}>Builder</Link>
      <Link className="strategy-link" to={routes.strategyDesigner}>Designer</Link>
      <Link className="strategy-link" to={routes.strategyQuantLab}>Quant Lab</Link>
      <Link className="strategy-link ml-auto" to={routes.strategyPromotions}>Compare retained runs</Link>
    </div>
    <div className="strategy-surface">
      <div className="strategy-toolbar p-3">
        <div className="min-w-48 flex-1"><Input type="search" aria-label="Search strategies" value={search}
          placeholder="Search name, instrument, status or tag" leadingIcon={<Search size={16} />}
          onChange={event => change({ search: event.target.value })} /></div>
        <Button size="sm" variant="outline" aria-expanded={filterOpen} onClick={() => setFilterOpen(!filterOpen)}>
          <Filter size={15} aria-hidden="true" />Filters {active.length || ""}</Button>
        <div><Select aria-label="Sort strategies by" value={sort} onChange={e => change({ sort: e.target.value as Field })}>{choices}</Select></div>
        <Button size="sm" variant="outline" aria-label={descending ? "Sort ascending" : "Sort descending"} onClick={() => toggleSort(sort)}>
          {descending ? <ArrowDown size={16} /> : <ArrowUp size={16} />}</Button>
        <Button variant="outline" size="sm" aria-pressed={summary} onClick={() => change({ summary: !summary })}>Summary</Button>
      </div>
      {filterOpen && <div className="strategy-toolbar border-t border-border p-3">
        <FormRow label="Filter field"><Select value={field} onChange={e => setField(e.target.value as Field)}>{choices}</Select></FormRow>
        <FormRow label="Contains" className="min-w-48 flex-1"><Input list="strategy-field-values" value={filters[field] ?? ""}
          onChange={e => change({ filters: { ...filters, [field]: e.target.value } })} /></FormRow>
        <datalist id="strategy-field-values">{[...new Set(data?.rows.map(row => row[field] || "Unknown"))].slice(0, 80)
          .map(value => <option key={value} value={value} />)}</datalist>
        <Button size="sm" variant="outline" className="self-end" onClick={() => change({ filters: {}, search: "" })}>Clear filters</Button>
      </div>}
      <div className="strategy-toolbar bg-secondary/40 px-3 py-2 text-xs">
        <span role="status">{loading ? (data ? "Loading research details…" : "Reading strategy sources…") : rows.length + " of " + (data?.rows.length ?? 0) + " strategies"}</span>
        {active.map(key => <Button key={key} size="sm" variant="outline" onClick={() => change({ filters: { ...filters, [key]: "" } })}>
          {fields[key]} · {filters[key]} ×</Button>)}
        <span className="ml-auto">Latest runs across revisions · Archive applies to linked projects.</span>
      </div>
      {error && <Failure error={error} retry={refresh} />}
      {!!data?.issues.length && <Callout tone="warning" title="Partial library">{data.issues.join(" · ")}</Callout>}
      {data && (!summary || !rows.length ? <DenseDataTable<Row> columns={columns()} rows={rows} getRowId={rowId}
        sort={{ columnId: sort, direction: descending ? "desc" : "asc" }} onToggleSort={id => toggleSort(id as Field)}
        ariaLabel="Strategies" emptyText={search || active.length ? "No matching strategies. Clear the search or filters." : "No strategies returned by available sources."} />
        : <ul className="divide-y divide-border">{rows.map(row => <li key={rowId(row)} className="grid gap-2 p-3 text-sm lg:grid-cols-[2fr_1fr_1fr]">
          <div><Link className="strategy-link font-semibold" to={strategyLink(row)}>{row.name}</Link> · {row.route} · {short(row.revision)}
            <p>{row.description || "No description"}</p>
            <p className="text-muted-foreground">{row.type} · {row.asset} · {row.symbols || "Instruments unknown"}</p>
            {row.tags && <p>Tags · {row.tags}</p>}
            <div className="strategy-toolbar mt-2">
              {row.result && <Link className="strategy-link" to={strategyLink(row, row.result)}>Review result</Link>}
              {["history", "builder"].includes(row.source) && <Link className="strategy-link" to={strategyLink(row, { workspace: "history" })}>History</Link>}
              <Link className="strategy-link" to={strategyLink(row, { workspace: "deploy" })}>Review compatibility</Link>
              {row.source === "builder" && !readOnly && row.lifecycle !== "Retired" &&
                <Link className="strategy-link" to={strategyLink(row, { workspace: "experiments" })}>Experiments</Link>}
            </div></div>
          <div><State value={row.lifecycle} /><p>Compatibility · {row.compatibility}</p><p>Project · {row.archive}</p></div>
          <div>Research · {row.research}<p>{row.blockers}</p><p>Freshness · {row.freshness === "Unknown" ? row.freshness : <Stamp value={row.freshness} />}</p></div>
        </li>)}</ul>)}
    </div>
  </section>;
}
