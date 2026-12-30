import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { ArrowLeft, ArrowRight } from "lucide-react";
import { Select } from "@/components/ui/select";
import { buildShownCsv, buildShownExport, downloadShownXlsx, type ShownFooterCell } from "@/lib/table-export";
import { Button } from "@/components/ui/button";
import { DenseDataTable, nextDenseSort, sortRowsByValue, type DenseDataTableColumn, type DenseDataTableProps, type DenseDataTableSortState } from "@/components/meridian/ui-kit-primitives";
import { isApiError } from "@/lib/api-errors";
import { downloadCsv, type CsvCell } from "@/lib/csv";
import { readEffectiveDensity } from "@/lib/density";
import { pluralizeCount } from "@/lib/format";
import { loadTableViews, safeTableCsv, saveTableView, type TableView } from "@/lib/table-workbench";
import { cn } from "@/lib/utils";
import "@/styles/table-workbench.css";

/** Search earns its toolbar space only once a table is long enough to need it. */
export const TABLE_SEARCH_MIN_ROWS = 10;
/** Priorities a table gives up, in order, when it would otherwise overflow its frame. */
const DROP_ORDER = ["low", "medium"] as const;

/** The table density that follows the operator's global density setting (Settings > Preferences). */
function tableDensity(): "compact" | "comfortable" {
  const scope = typeof document === "undefined" ? null : document.body.getAttribute("data-theme-density");
  return (scope ?? readEffectiveDensity()) === "spacious" ? "comfortable" : "compact";
}

function useGlobalTableDensity(): "compact" | "comfortable" {
  const [density, setDensity] = useState(tableDensity);
  useEffect(() => {
    const update = () => setDensity(tableDensity());
    update();
    if (typeof MutationObserver === "undefined") return;
    const observer = new MutationObserver(update);
    observer.observe(document.body, { attributes: true, attributeFilter: ["data-theme-density"] });
    return () => observer.disconnect();
  }, []);
  return density;
}

/** Bulk actions for checked rows. The bar floats over the table foot and exists only while rows are selected. */
export interface TableWorkbenchSelection {
  count: number;
  /** Singular noun for the selected things, e.g. "inbox item". Defaults to "row". */
  noun?: string;
  actions: ReactNode;
  onClear: () => void;
}

export interface TableWorkbenchColumn<T> extends DenseDataTableColumn<T> {
  /**
   * How much the column matters when the table sits beside a detail rail. "low" columns are
   * dropped first, then "medium", so the table never clips or scrolls sideways; "high" (the
   * default) always stays. A dropped column is still in the Columns menu and in exports.
   */
  priority?: "high" | "medium" | "low";
  /**
   * Let this column's text wrap (a title with a sentence under it). The table then narrows by
   * wrapping it before any column is dropped; figures and identifiers stay on one line.
   */
  wrap?: boolean;
  /**
   * Return true when this row has no value for the column. When every loaded row is empty, the
   * column is left out and `emptyNote` is said once in the toolbar instead of the same
   * placeholder on every row. A column with any value stays.
   */
  hideWhenEmpty?: (row: T) => boolean;
  /** The note shown once when every row is empty, e.g. "Due: no item has a due time". */
  emptyNote?: string;
  /** Original source value, before financial display formatting. Omit for action columns. */
  exportValue?: (row: T) => CsvCell;
  /** Use only for exact, unformatted decimal source strings. Text never acquires numeric semantics implicitly. */
  exportType?: "decimal" | "text";
  /** The value as the table shows it, for "Export as shown" (e.g. "120,500.00"). Falls back to `exportValue`. */
  exportDisplay?: (row: T) => string | null | undefined;
  /** Spreadsheet number format for this column's numbers in XLSX, e.g. "#,##0.00;(#,##0.00)". */
  exportNumberFormat?: string;
}

/** Bind explicit source cells; rendered JSX is never parsed back into financial values. */
export function tableColumnsWithExport<T>(columns: DenseDataTableColumn<T>[], accessors: Record<string, (row: T) => CsvCell>): TableWorkbenchColumn<T>[] {
  return columns.map(column => ({ ...column, exportValue: accessors[column.id] }));
}

export interface TableWorkbenchProps<T> extends Omit<DenseDataTableProps<T>, "columns"> {
  workbenchId: string;
  /** Include tenant/account/book identity when the same table remains mounted across scope changes. */
  sourceKey?: string;
  columns: TableWorkbenchColumn<T>[];
  searchText?: string;
  onSearchTextChange?: (value: string) => void;
  getSearchText?: (row: T) => string;
  filters?: ReactNode;
  /** Keep query controls visible; disclose column, density, export and saved-view tools. */
  compactToolbar?: boolean;
  filterState?: Record<string, string>;
  onRestoreFilters?: (filters: Record<string, string>) => void;
  onRestoreView?: (view: TableView) => void;
  /** True only when rows cover the entire authorized query population, before the DOM row cap. */
  completePopulation?: boolean;
  sourceDescription: string;
  /** Source-provided scope, denomination, basis and observation time; never inferred from display values. */
  exportContext?: Record<string, string>;
  /** Name a deliberately bounded source explicitly, for example Export preview CSV. */
  exportLabel?: string;
  /** Grouped tables count displayed rows separately from matching parent records. */
  countUnit?: "row" | "match";
  /** Bulk-selection bar, shown only while `selection.count > 0`. */
  selection?: TableWorkbenchSelection;
  /**
   * The totals row for "Export as shown", keyed by column id, matching `footerCells` on screen.
   * A cell is a raw value or `{ value, display }` with the text the footer shows.
   */
  footerExport?: Partial<Record<string, ShownFooterCell>>;
  /** Compute shared column precision once, only when the user requests a spreadsheet. */
  getXlsxNumberFormats?: () => Partial<Record<string, string>>;
  /** Server export for paginated or incomplete populations. Must use the active query. */
  onExportAll?: (columns: string[], search: string, sort?: DenseDataTableSortState | null, signal?: AbortSignal) => Promise<void>;
}

export function TableWorkbench<T>({ workbenchId, sourceKey = "", columns, rows, searchText: controlledSearch,
  onSearchTextChange, getSearchText, filters, compactToolbar = false, filterState, onRestoreFilters, onRestoreView, completePopulation = false,
  sourceDescription, exportContext, exportLabel = "Export CSV", countUnit = "match", onExportAll, footerExport, getXlsxNumberFormats, selection, sort, onToggleSort, defaultSort = null,
  hiddenColumnIds: controlledHiddenColumnIds, onHiddenColumnIdsChange, ...tableProps }: TableWorkbenchProps<T>) {
  const id = useId();
  const [localSearch, setLocalSearch] = useState("");
  const search = controlledSearch ?? localSearch;
  const [visibleIds, setVisibleIds] = useState<string[]>(columns.filter(column => !column.defaultHidden).map(column => column.id));
  const columnSchema = JSON.stringify(columns.map(column => [column.id, Boolean(column.defaultHidden)]));
  const previousSchema = useRef({ workbenchId, columnIds: columns.map(column => column.id) });
  // Density is one global preference, not a control on every table.
  const density = useGlobalTableDensity();
  // How many priority tiers (see DROP_ORDER) are currently dropped to keep the table inside its frame.
  const [widths, setWidths] = useState(() => new Map<string, number>());
  const [tabDividers, setTabDividers] = useState(false);
  const [pinFirst, setPinFirst] = useState(true);
  const [dropLevel, setDropLevel] = useState(0);
  const droppedAtWidth = useRef<number[]>([]);
  const [localSort, setLocalSort] = useState<DenseDataTableSortState | null>(defaultSort);
  const ownsSort = onToggleSort === undefined && columns.some(column => column.sortValue !== undefined);
  const sortColumn = ownsSort ? columns.find(column => column.id === localSort?.columnId && column.sortValue) : undefined;
  const effectiveSort = ownsSort ? sortColumn ? localSort : null : sort;
  const toggleSort = ownsSort ? (columnId: string) => {
    const column = columns.find(candidate => candidate.id === columnId);
    if (column?.sortValue) setLocalSort(current => nextDenseSort(current, column));
  } : onToggleSort;
  const [views, setViews] = useState<TableView[]>([]);
  const [selectedView, setSelectedView] = useState("");
  const [viewName, setViewName] = useState("");
  const [saving, setSaving] = useState(false);
  const [exporting, setExporting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState("");
  // Set when the host definitively refuses saved views for this table (403) or has none (501).
  const [viewsRefused, setViewsRefused] = useState<string | null>(null);
  const [viewsLoadFailed, setViewsLoadFailed] = useState(false);
  const frame = useRef<HTMLDivElement>(null);
  const [scrollEdges, setScrollEdges] = useState({ left: false, right: false });
  const session = useRef(0);
  const writeController = useRef<AbortController | null>(null);
  // Saving disables its button, and a browser moves focus off a disabled element to <body>.
  // Hand focus back to the button when the save settles, so the operator stays in the menu (Escape still closes it).
  const saveButton = useRef<HTMLButtonElement>(null);
  const refocusSaveButton = useRef(false);
  useEffect(() => {
    if (saving || !refocusSaveButton.current) return;
    refocusSaveButton.current = false;
    if (!document.activeElement || document.activeElement === document.body) saveButton.current?.focus();
  }, [saving]);
  useEffect(() => {
    const schema = JSON.parse(columnSchema) as [string, boolean][];
    const columnIds = schema.map(([columnId]) => columnId);
    const defaults = schema.filter(([, hidden]) => !hidden).map(([columnId]) => columnId);
    const previous = previousSchema.current;
    previousSchema.current = { workbenchId, columnIds };
    setWidths(new Map());
    setDropLevel(0);
    if (previous.workbenchId !== workbenchId) {
      setPinFirst(true);
      setTabDividers(false);
    }
    setVisibleIds(current => {
      if (previous.workbenchId !== workbenchId) return defaults.length ? defaults : columnIds;
      // Preserve hidden columns and saved-view order for surviving fields, but show
      // new result fields immediately rather than retaining an empty old SQL schema.
      const retained = [...current.filter(columnId => columnIds.includes(columnId)),
        ...defaults.filter(columnId => !previous.columnIds.includes(columnId))];
      const next = retained.length ? retained : defaults.length ? defaults : columnIds;
      return next.length === current.length && next.every((columnId, index) => columnId === current[index]) ? current : next;
    });
    setSelectedView("");
  }, [workbenchId, columnSchema]);
  useEffect(() => {
    const controller = new AbortController();
    const current = ++session.current;
    writeController.current?.abort();
    writeController.current = new AbortController();
    setSaving(false); setExporting(false); setError(null); setNotice("");
    setViews([]);
    setSelectedView("");
    setViewsRefused(null); setViewsLoadFailed(false);
    loadTableViews(workbenchId, controller.signal).then(result => {
      if (current === session.current && !controller.signal.aborted) setViews(result);
    }).catch((cause: unknown) => {
      if (controller.signal.aborted || current !== session.current) return;
      setViewsLoadFailed(true);
      const refused = isApiError(cause) && cause.status === 403 ? "Saved views aren't available for this table with your current permissions."
        : isApiError(cause) && cause.status === 501 ? "Saved views aren't available for this table on this host." : null;
      setViewsRefused(refused);
      setNotice(refused ?? "Saved views unavailable. You can continue reviewing this table.");
    });
    return () => { controller.abort(); writeController.current?.abort(); ++session.current; };
  }, [workbenchId, sourceKey]);
  const controlledVisibility = controlledHiddenColumnIds !== undefined && onHiddenColumnIdsChange !== undefined;
  const hasDeclaredHideableColumns = columns.some(column => column.hideable || column.defaultHidden);
  const hideableColumns = hasDeclaredHideableColumns ? columns.filter(column => column.hideable || column.defaultHidden) : columns;
  const effectiveVisibleIds = controlledVisibility
    ? [...visibleIds, ...columns.map(column => column.id).filter(columnId => !visibleIds.includes(columnId))]
      .filter(columnId => !controlledHiddenColumnIds.includes(columnId) || !hideableColumns.some(column => column.id === columnId))
    : visibleIds;
  const visibleColumns = effectiveVisibleIds.map(columnId => columns.find(column => column.id === columnId)).filter((column): column is TableWorkbenchColumn<T> => Boolean(column));
  // Beside a detail rail the table drops its least important columns rather than clipping the
  // last one or scrolling sideways: one tier at a time, only while the table really overflows.
  const droppedPriorities: readonly string[] = DROP_ORDER.slice(0, dropLevel);
  // A column with no value in any loaded row says so once instead of repeating a placeholder.
  const emptyColumns = rows.length > 0
    ? visibleColumns.filter(column => column.hideWhenEmpty && rows.every(row => column.hideWhenEmpty!(row)))
    : [];
  const populatedColumns = visibleColumns.filter(column => !emptyColumns.includes(column));
  // Explicit sizing takes precedence over responsive hiding. Keep at least one column.
  const candidates = populatedColumns.filter(column => !droppedPriorities.includes(column.priority ?? "high"));
  const sized = populatedColumns.some(column => widths.has(column.id));
  const fittedColumns = sized ? populatedColumns : candidates.length ? candidates : visibleColumns.slice(0, 1);
  const nextDroppableTier = DROP_ORDER.slice(dropLevel).findIndex(tier => populatedColumns.some(column => column.priority === tier));
  const droppedColumnCount = Math.max(0, populatedColumns.length - fittedColumns.length);
  // TableWorkbench owns the single Columns control, including caller-owned URL state.
  // DenseDataTable must render these exact fields without a second visibility layer.
  const tableColumns = fittedColumns.map(column => ({ ...column, hideable: false, defaultHidden: false,
    numeric: column.numeric ?? (column.exportType === "decimal" || column.align === "right"),
    sizing: column.label || column.srLabel ? {
      width: widths.get(column.id),
      tabbable: tabDividers,
      onResize: (value: number | undefined) => resizeColumn(column.id, value)
    } : undefined,
    className: column.wrap ? cn(column.className, "table-workbench-cell--wrap") : column.className,
    sortable: ownsSort ? Boolean(column.sortValue) : column.sortable }));
  function changeVisibleIds(next: string[]) {
    const required = hasDeclaredHideableColumns ? columns.filter(column => !column.hideable && !column.defaultHidden).map(column => column.id) : [];
    const valid = [...next, ...required.filter(columnId => !next.includes(columnId))];
    setVisibleIds(valid);
    if (controlledVisibility) onHiddenColumnIdsChange(columns.filter(column => !valid.includes(column.id)).map(column => column.id));
  }
  useEffect(() => {
    const scroller = frame.current?.querySelector<HTMLElement>(".dense-data-table-wrap");
    if (!scroller) return;
    const update = () => {
      const left = scroller.scrollLeft > 1;
      const right = scroller.scrollLeft + scroller.clientWidth < scroller.scrollWidth - 1;
      setScrollEdges(current => current.left === left && current.right === right ? current : { left, right });
      const width = scroller.clientWidth;
      // A wide pinned identifier must never cover the remaining scrollable fields.
      const first = scroller.querySelector("thead th")?.getBoundingClientRect().width ?? 0;
      scroller.toggleAttribute("data-wide-first", width > 0 && first > width * 0.55);
      if (!sized && width > 0 && scroller.scrollWidth > width + 1 && nextDroppableTier >= 0) {
        // Still too wide: give up the next tier that has columns, and remember the width it happened at.
        const level = dropLevel + nextDroppableTier + 1;
        droppedAtWidth.current[level] = width;
        setDropLevel(level);
      } else if (dropLevel > 0 && width > (droppedAtWidth.current[dropLevel] ?? Infinity) + 48) {
        // The frame grew (the rail closed, the window widened): try the fuller table again.
        setDropLevel(0);
      }
    };
    update();
    scroller.addEventListener("scroll", update, { passive: true });
    window.addEventListener("resize", update);
    const observer = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(update);
    observer?.observe(scroller);
    const table = scroller.querySelector("table");
    if (table) observer?.observe(table);
    return () => { scroller.removeEventListener("scroll", update); window.removeEventListener("resize", update); observer?.disconnect(); };
  }, [visibleIds, rows, density, search, dropLevel, nextDroppableTier, widths, sized, controlledHiddenColumnIds]);
  const filteredRows = useMemo(() => {
    const query = search.trim().toLocaleLowerCase();
    const matches = query && getSearchText ? rows.filter(row => getSearchText(row).toLocaleLowerCase().includes(query)) : rows;
    return sortColumn?.sortValue && effectiveSort ? sortRowsByValue(matches, sortColumn.sortValue, effectiveSort.direction) : matches;
  }, [rows, search, getSearchText, sortColumn, effectiveSort]);
  const resultCount = countUnit === "row"
    ? pluralizeCount(filteredRows.length, "row")
    : pluralizeCount(filteredRows.length, "match", { plural: "matches" });
  const filteredCount = countUnit === "row"
    ? pluralizeCount(filteredRows.length, "filtered row")
    : pluralizeCount(filteredRows.length, "filtered match", { plural: "filtered matches" });
  const exportColumns = visibleColumns.filter(column => column.exportValue);
  function setSearch(value: string) {
    if (onSearchTextChange) onSearchTextChange(value);
    else setLocalSearch(value);
  }
  function restoreView(viewId: string) {
    const view = views.find(candidate => candidate.viewId === viewId);
    if (!view) { setSelectedView(viewId); return; }
    const validIds = view.columnIds.filter(columnId => columns.some(column => column.id === columnId));
    if (!validIds.length) {
      // Applying search and sort over the current columns would misrepresent the saved view.
      setSelectedView("");
      setNotice(`${view.label} couldn't be applied: its columns were removed from this table. Save it again under the same name to update it.`);
      return;
    }
    setSelectedView(viewId);
    changeVisibleIds(validIds);
    const skipped = view.columnIds.length - validIds.length;
    setSearch(view.searchText);
    if (ownsSort) setLocalSort(view.sortColumnId && columns.some(column => column.id === view.sortColumnId && column.sortValue)
      ? { columnId: view.sortColumnId, direction: view.sortDirection === "desc" ? "desc" : "asc" } : null);
    onRestoreFilters?.(view.filters ?? {});
    onRestoreView?.(view);
    setViewName(view.isReadOnly ? `${view.label} copy` : view.label);
    const skippedNote = skipped > 0
      ? ` ${skipped === 1 ? "1 saved column no longer exists and was" : `${skipped} saved columns no longer exist and were`} skipped.` : "";
    setNotice(view.isReadOnly ? `Legacy tenant view. Save a copy to your account.${skippedNote}` : `Restored ${view.label}.${skippedNote}`);
  }
  // Saving under an existing personal name replaces that view on the host (same id), so say so up front.
  const replaceTarget = viewName.trim()
    ? views.find(view => !view.isReadOnly && view.label.trim().toLowerCase() === viewName.trim().toLowerCase()) : undefined;
  async function saveView() {
    if (!viewName.trim()) { setError("Enter a view name."); return; }
    const current = session.current;
    refocusSaveButton.current = saveButton.current !== null && document.activeElement === saveButton.current;
    setSaving(true); setError(null);
    try {
      const saved = await saveTableView(workbenchId, { label: viewName.trim(), searchText: search,
        columnIds: visibleColumns.map(column => column.id), density,
        sortColumnId: effectiveSort?.columnId, sortDirection: effectiveSort?.direction, filters: filterState }, writeController.current?.signal);
      if (current !== session.current) return;
      const replaced = views.some(view => view.viewId === saved.viewId);
      const sameName = (view: TableView) => !view.isReadOnly && view.label.trim().toLowerCase() === saved.label.trim().toLowerCase();
      // The host folds same-named personal views into one, so drop any local duplicates too.
      setViews(existing => [...existing.filter(view => view.viewId !== saved.viewId && !sameName(view)), saved]
        .sort((left, right) => left.label.localeCompare(right.label, undefined, { sensitivity: "base" })));
      setSelectedView(saved.viewId);
      setNotice(replaced ? `Updated ${saved.label} in your account.` : `Saved ${saved.label} to your account.`);
    } catch (cause) { if (current === session.current) setError(cause instanceof Error ? cause.message : "View could not be saved."); }
    finally { if (current === session.current) setSaving(false); }
  }
  async function exportAll() {
    const current = session.current;
    const signal = writeController.current?.signal;
    setExporting(true); setError(null);
    try {
      if (onExportAll) {
        await onExportAll(exportColumns.map(column => column.id), search, effectiveSort, signal);
        if (current === session.current && !signal?.aborted) setNotice("Exported all authorized matches for the active query.");
      }
      else if (completePopulation) {
        const context = { Source: sourceDescription, ...exportContext, "Exported at UTC": new Date().toISOString() };
        const csv = safeTableCsv([...exportColumns.map(column => column.label), ...Object.keys(context).map(key => `Context · ${key}`)],
          filteredRows.map(row => [...exportColumns.map(column => {
            const value = column.exportValue!(row);
            return column.exportType === "decimal" && typeof value === "string" ? { kind: "decimal" as const, value } : value;
          }), ...Object.values(context)]));
        if (!downloadCsv(`${workbenchId}-${new Date().toISOString().replace(/[:.]/g, "-")}.csv`, csv)) throw new Error("CSV downloads are unavailable in this browser.");
        setNotice(`Exported all ${filteredCount}. ${sourceDescription}`);
      }
    } catch (cause) { if (current === session.current && !signal?.aborted) setError(cause instanceof Error ? cause.message : "Export failed. No complete export was produced."); }
    finally { if (current === session.current) setExporting(false); }
  }
  /**
   * Export as shown (UX Phase E): the visible columns in screen order, values formatted as the table
   * shows them, and the totals row. Only from a complete loaded population; a server-paged table
   * exports through the server as CSV only.
   */
  const shownColumns = visibleColumns.filter(column => column.exportValue || column.exportDisplay);
  const shownUnavailable = !completePopulation ? "Export as shown needs the complete population loaded. Use the CSV export, which the server produces." : !shownColumns.length ? "No exportable columns are visible." : null;
  async function exportShown(format: "csv" | "xlsx") {
    const current = session.current;
    setExporting(true); setError(null);
    try {
      const formats = format === "xlsx" ? getXlsxNumberFormats?.() : undefined;
      const fields = formats ? shownColumns.map(column => ({
        ...column, exportNumberFormat: Object.hasOwn(formats, column.id) ? formats[column.id] : column.exportNumberFormat
      })) : shownColumns;
      const footer = footerExport ? { cells: footerExport, label: tableProps.footerLabel ?? "Totals" } : null;
      const model = format === "xlsx" ? buildShownExport(fields, filteredRows, footer) : null;
      const context = { Source: sourceDescription, ...exportContext, "Exported at UTC": new Date().toISOString() };
      const stamp = new Date().toISOString().replace(/[:.]/g, "-");
      let hasTotals: boolean;
      if (model) {
        hasTotals = Boolean(model.footer);
        await downloadShownXlsx(`${workbenchId}-${stamp}.xlsx`, model, context, tableProps.ariaLabel);
      } else {
        const result = buildShownCsv(fields, filteredRows, footer, context);
        hasTotals = result.hasTotals;
        const csv = result.csv;
        if (!downloadCsv(`${workbenchId}-${stamp}-as-shown.csv`, csv)) throw new Error("CSV downloads are unavailable in this browser.");
      }
      if (current === session.current) setNotice(`Exported ${pluralizeCount(filteredRows.length, "row")} as shown${hasTotals ? " with totals" : ""} (${format.toUpperCase()}).`);
    } catch (cause) { if (current === session.current) setError(cause instanceof Error ? cause.message : "Export failed. No file was produced."); }
    finally { if (current === session.current) setExporting(false); }
  }
  function resizeColumn(id: string, value: number | undefined) {
    setDropLevel(0);
    setWidths(previous => {
      const next = new Map(previous);
      if (value == null) next.delete(id);
      else next.set(id, value);
      return next;
    });
  }
  function moveColumn(columnId: string, direction: number) {
    const next = [...effectiveVisibleIds];
    const from = next.indexOf(columnId);
    const to = from + direction;
    if (from < 0 || to < 0 || to >= next.length) return;
    next.splice(from, 1);
    next.splice(to, 0, columnId);
    setVisibleIds(next);
  }
  const columnControls = <>
    {[...visibleColumns, ...columns.filter(column => !effectiveVisibleIds.includes(column.id))].map(column => {
      const index = effectiveVisibleIds.indexOf(column.id);
      const label = column.label || column.srLabel || column.id;
      const width = widths.get(column.id);
      const presets = [96, 144, 200, 320, 480];
      if (width && !presets.includes(width)) presets.push(width);
      return <div key={column.id} className="table-column-option">
        {hideableColumns.includes(column) ? <label><input type="checkbox" checked={index >= 0}
          disabled={visibleColumns.length === 1 && index >= 0}
          onChange={event => changeVisibleIds(event.target.checked ? [...effectiveVisibleIds, column.id] : effectiveVisibleIds.filter(value => value !== column.id))} />{label}</label>
          : <span>{label}</span>}
        {index >= 0 && <>
          <Select aria-label={`Minimum width for ${label}`} value={width ?? ""}
            onChange={event => resizeColumn(column.id, Number(event.target.value) || undefined)}>
            <option value="">Auto</option>
            {presets.sort((a, b) => a - b).map(size => <option key={size} value={size}>{size} px</option>)}
          </Select>
          <button type="button" aria-label={`Move ${label} left`} aria-disabled={index === 0} onClick={() => moveColumn(column.id, -1)}><ArrowLeft aria-hidden="true" size={14} /></button>
          <button type="button" aria-label={`Move ${label} right`} aria-disabled={index === visibleColumns.length - 1} onClick={() => moveColumn(column.id, 1)}><ArrowRight aria-hidden="true" size={14} /></button>
        </>}
      </div>;
    })}
    <label><input type="checkbox" checked={tabDividers} onChange={event => setTabDividers(event.target.checked)} />Tab through column dividers</label>
    <label><input type="checkbox" checked={pinFirst} onChange={event => setPinFirst(event.target.checked)} />Pin first column when it fits</label>
    <Button size="sm" variant="outline" onClick={() => {
      setWidths(new Map());
      setDropLevel(0);
      setPinFirst(true);
      setTabDividers(false);
      const defaults = columns.filter(column => !column.defaultHidden);
      changeVisibleIds((defaults.length ? defaults : columns).map(column => column.id));
    }}>Reset columns</Button>
  </>;
  const searchable = Boolean(getSearchText || onSearchTextChange);
  // A short table is read, not searched. An active query keeps the field so it can be cleared.
  // A server-backed table (`onExportAll`) searches a population larger than the loaded rows, so
  // its row count says nothing about whether search is needed.
  const showSearch = searchable && (rows.length > TABLE_SEARCH_MIN_ROWS || search.trim() !== "" || onExportAll !== undefined);
  const closeOnEscape = (event: KeyboardEvent<HTMLDetailsElement>) => {
    if (event.key === "Escape") {
      event.preventDefault();
      event.currentTarget.open = false;
      event.currentTarget.querySelector("summary")?.focus();
    }
  };
  const exportControl = <Button size="sm" variant="outline" onClick={() => void exportAll()} disabled={exporting || !exportColumns.length || (!completePopulation && !onExportAll)}
    title={!completePopulation && !onExportAll ? "A complete authorized source is required before export." : `Export all ${filteredCount}. ${sourceDescription}`}>{exporting ? "Exporting…" : exportLabel}</Button>;
  const shownExportControls = <>
    <Button size="sm" variant="outline" onClick={() => void exportShown("csv")} disabled={exporting || Boolean(shownUnavailable)} disabledReason={shownUnavailable}
      title={shownUnavailable ?? "Visible columns in screen order, formatted as shown, with totals."}>Export as shown · CSV</Button>
    <Button size="sm" variant="outline" onClick={() => void exportShown("xlsx")} disabled={exporting || Boolean(shownUnavailable)} disabledReason={shownUnavailable}
      title={shownUnavailable ?? "Visible columns in screen order as a spreadsheet, numbers kept as numbers, with totals."}>Export as shown · XLSX</Button>
  </>;
  const viewControls = <>
    <label>Saved views<Select value={selectedView} disabled={Boolean(viewsRefused)} title={viewsRefused ?? undefined} onChange={event => restoreView(event.target.value)}><option value="">Current view</option>{views.map(view => <option key={view.viewId} value={view.viewId}>{view.label}{view.isReadOnly ? " · Legacy tenant view" : ""}</option>)}</Select></label>
    <label>View name<input value={viewName} maxLength={100} disabled={Boolean(viewsRefused)} onChange={event => setViewName(event.target.value)} /></label>
    <Button ref={saveButton} size="sm" onClick={() => void saveView()} disabled={saving || Boolean(viewsRefused)} disabledReason={viewsRefused ?? undefined}
      title={replaceTarget ? `A view named ${replaceTarget.label} exists. Saving replaces it with the current table.` : undefined}>
      {saving ? "Saving…" : replaceTarget ? `Replace “${replaceTarget.label}”` : "Save to my account"}</Button>
    {viewsRefused ? <p className="text-muted-foreground text-xs">{viewsRefused}</p> : null}
  </>;
  const unavailableViews = compactToolbar && viewsLoadFailed && (notice === viewsRefused || notice === "Saved views unavailable. You can continue reviewing this table.");

  return (
    <section className={cn("table-workbench", `table-workbench--${density}`, fittedColumns.some(column => column.wrap) && "table-workbench--wrapping")} aria-label={`${tableProps.ariaLabel} controls and results`}>
      <div className={cn("table-workbench-toolbar", compactToolbar && "table-workbench-toolbar--compact")} role="group" aria-label={`${tableProps.ariaLabel} table controls`}>
        {showSearch ? <label className="table-workbench-search" htmlFor={`${id}-search`}>Search
          <input id={`${id}-search`} type="search" value={search} onChange={event => setSearch(event.target.value)} />
        </label> : null}
        {filters}
        {showSearch || filters ? <span className="table-workbench-count">{resultCount}</span> : null}
        <div className="table-workbench-tools">
          {emptyColumns.map(column => <span key={`empty-${column.id}`} className="table-workbench-view-notice" data-empty-column={column.id}>{column.emptyNote ?? `${column.label}: no values`}</span>)}
          {droppedColumnCount > 0 ? <span className="table-workbench-view-notice" title="Widen the table or close the detail pane to show every column. Hidden columns are still exported.">{pluralizeCount(droppedColumnCount, "column")} hidden to fit</span> : null}
          {unavailableViews ? <span role="status" title={notice} className="table-workbench-view-notice">Views unavailable</span> : null}
          {compactToolbar ? <details name={id} className="table-workbench-disclosure" onKeyDown={closeOnEscape}>
            <summary aria-label={`${tableProps.ariaLabel} table options`}>Table options</summary>
            <div className="table-workbench-menu table-workbench-options">
              <fieldset><legend>Columns</legend>{columnControls}</fieldset>
              {exportControl}
              {shownExportControls}
              <fieldset><legend>Save view</legend>{viewControls}</fieldset>
            </div>
          </details> : <>
            <details name={id} className="table-workbench-disclosure" onKeyDown={closeOnEscape}><summary>Columns</summary><div className="table-workbench-menu">{columnControls}</div></details>
            <details name={id} className="table-workbench-disclosure" onKeyDown={closeOnEscape}>
              <summary className="table-workbench-more" aria-label={`${tableProps.ariaLabel} more table actions`} title="Export and saved views"><span aria-hidden="true">⋯</span></summary>
              <div className="table-workbench-menu table-workbench-options">
                {exportControl}
                {shownExportControls}
                <fieldset><legend>Save view</legend>{viewControls}</fieldset>
              </div>
            </details>
          </>}
        </div>
      </div>
      {error ? <p role="alert" className="text-danger text-sm">{error}</p> : null}
      {notice && !unavailableViews ? <p role="status" className="text-muted-foreground text-xs">{notice}</p> : null}
      <div ref={frame} data-pin-first={pinFirst} className="table-workbench-frame" data-scroll-left={scrollEdges.left} data-scroll-right={scrollEdges.right}>
        <DenseDataTable {...tableProps} columns={tableColumns} rows={filteredRows} sort={effectiveSort} onToggleSort={toggleSort} />
      </div>
      {selection && selection.count > 0 ? (
        <div className="table-workbench-selection" role="region" aria-label={`${tableProps.ariaLabel} selection actions`}>
          <span className="table-workbench-selection-count" role="status">{pluralizeCount(selection.count, selection.noun ?? "row")} selected</span>
          {selection.actions}
          <Button type="button" size="sm" variant="ghost" onClick={selection.onClear}>Clear selection</Button>
        </div>
      ) : null}
    </section>
  );
}
