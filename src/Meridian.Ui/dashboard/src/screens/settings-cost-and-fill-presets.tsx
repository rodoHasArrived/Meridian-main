import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { Coins } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { formatCommission, formatParticipation, humanizeEnumName } from "@/components/meridian/run-execution-assumptions-panel";
import {
  costAndFillPresetErrorCode,
  createCostAndFillPreset,
  getCostAndFillPresetCatalog,
  setDefaultCostAndFillPreset,
  updateCostAndFillPreset
} from "@/lib/api/cost-and-fill-presets.api";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import {
  COMMISSION_KIND_OPTIONS,
  FILL_CONSERVATISM_OPTIONS,
  FILL_TIMING_OPTIONS,
  formFromSettings,
  sameSettings,
  settingsFromForm,
  type CostAndFillPresetForm
} from "@/screens/settings-cost-and-fill-presets.form";
import type { CostAndFillPreset, CostAndFillPresetCatalog } from "@/types/cost-and-fill-presets";

export const COST_AND_FILL_PRESETS_SECTION_ID = "cost-and-fill-presets";

type EditorMode = { kind: "revise"; presetId: string } | { kind: "create" } | null;

type LoadState =
  | { status: "loading" }
  | { status: "ready"; catalog: CostAndFillPresetCatalog }
  | { status: "error"; message: string };

function errorMessage(error: unknown, fallback: string): string {
  if (costAndFillPresetErrorCode(error) === "stale_version")
    return "Someone saved a newer version of this preset first. The list now shows it; review it and apply your change again.";
  return error instanceof Error && error.message ? error.message : fallback;
}

function changedAt(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toISOString().slice(0, 16).replace("T", " ") + " UTC";
}

const columns: DenseDataTableColumn<CostAndFillPreset>[] = [
  {
    id: "name",
    label: "Preset",
    rowHeader: true,
    sortValue: preset => preset.name,
    render: preset => (
      <span className="flex flex-wrap items-center gap-1.5">
        <span className="font-medium">{preset.name}</span>
        {preset.isDefault ? <Badge variant="default">Host default</Badge> : null}
        {preset.isBuiltIn ? <Badge variant="outline">Built in</Badge> : null}
      </span>
    )
  },
  { id: "version", label: "Version", numeric: true, sortValue: preset => preset.current.version, render: preset => preset.current.version },
  { id: "commission", label: "Commission", render: preset => formatCommission(preset.current.settings) },
  { id: "slippage", label: "Slippage", numeric: true, sortValue: preset => preset.current.settings.slippageBasisPoints, render: preset => `${preset.current.settings.slippageBasisPoints} bps` },
  {
    id: "fills",
    label: "Fills",
    render: preset => `${humanizeEnumName(preset.current.settings.fillTiming)}, ${humanizeEnumName(preset.current.settings.fillConservatism).toLowerCase()}`
  },
  {
    id: "changed",
    label: "Last change",
    render: preset => (
      <span className="text-xs text-muted-foreground">
        {changedAt(preset.current.changedAtUtc)} by {preset.current.changedBy}: {preset.current.reason}
      </span>
    )
  }
];

/**
 * Settings editor for host-scoped cost and fill presets. Every change adds a version with a reason;
 * earlier versions never change, and runs record the version they used.
 */
export function SettingsCostAndFillPresetsSection() {
  const [state, setState] = useState<LoadState>({ status: "loading" });
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [mode, setMode] = useState<EditorMode>(null);
  const [form, setForm] = useState<CostAndFillPresetForm | null>(null);
  const [name, setName] = useState("");
  const [reason, setReason] = useState("");
  const [defaultReason, setDefaultReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [problems, setProblems] = useState<string[]>([]);

  const load = useCallback((signal?: AbortSignal) => {
    return getCostAndFillPresetCatalog({ signal })
      .then(catalog => {
        if (signal?.aborted) return;
        setState({ status: "ready", catalog });
        setSelectedId(current => current && catalog.presets.some(preset => preset.presetId === current)
          ? current
          : catalog.defaultPresetId);
      })
      .catch(cause => {
        if (!signal?.aborted) setState({ status: "error", message: errorMessage(cause, "Cost and fill presets could not be loaded.") });
      });
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);
  useOnGlobalRefresh(() => { void load(); });

  const catalog = state.status === "ready" ? state.catalog : null;
  const selected = useMemo(
    () => catalog?.presets.find(preset => preset.presetId === selectedId) ?? null,
    [catalog, selectedId]);

  function resetFeedback() {
    setMessage("");
    setError("");
    setProblems([]);
  }

  function startRevise(preset: CostAndFillPreset) {
    resetFeedback();
    setMode({ kind: "revise", presetId: preset.presetId });
    setForm(formFromSettings(preset.current.settings));
    setReason("");
  }

  function startCreate() {
    resetFeedback();
    setMode({ kind: "create" });
    setForm(formFromSettings((selected ?? catalog?.presets[0])?.current.settings ?? {
      commissionKind: "PerShare", commissionRate: 0, commissionMinimum: 0, commissionMaximum: null,
      slippageBasisPoints: 0, marketImpactCoefficient: 0, maxParticipationRate: 0,
      fillTiming: "NextBar", fillConservatism: "Conservative"
    }));
    setName("");
    setReason("");
  }

  function cancel() {
    setMode(null);
    setForm(null);
    setProblems([]);
  }

  async function run(task: () => Promise<string>) {
    setBusy(true);
    setError("");
    setMessage("");
    try {
      const done = await task();
      setMessage(done);
      setMode(null);
      setForm(null);
    } catch (cause) {
      setError(errorMessage(cause, "The preset change was not saved."));
      if (costAndFillPresetErrorCode(cause) === "stale_version") {
        setMode(null);
        setForm(null);
      }
    } finally {
      setBusy(false);
      await load();
    }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!form || !mode) return;
    const parsed = settingsFromForm(form);
    const local = parsed.ok === false ? [...parsed.problems] : [];
    if (!reason.trim()) local.push("Give a reason; it is kept with the version.");
    if (mode.kind === "create" && !name.trim()) local.push("Name the preset.");
    const revised = mode.kind === "revise" ? catalog?.presets.find(preset => preset.presetId === mode.presetId) : undefined;
    if (parsed.ok && revised && sameSettings(parsed.settings, revised.current.settings))
      local.push("Change at least one setting; a new version must differ from the current one.");
    setProblems(local);
    if (local.length > 0 || !parsed.ok) return;

    if (mode.kind === "create") {
      void run(async () => {
        const created = await createCostAndFillPreset({ name: name.trim(), settings: parsed.settings, reason: reason.trim() });
        setSelectedId(created.presetId);
        return `Created ${created.name} at version 1.`;
      });
    } else if (revised) {
      void run(async () => {
        const updated = await updateCostAndFillPreset(revised.presetId,
          { expectedVersion: revised.current.version, settings: parsed.settings, reason: reason.trim() });
        return `Saved ${updated.name} version ${updated.current.version}. Earlier runs keep the version they used.`;
      });
    }
  }

  function makeDefault(preset: CostAndFillPreset) {
    if (!defaultReason.trim()) {
      setProblems(["Give a reason for changing the host default."]);
      return;
    }
    setProblems([]);
    void run(async () => {
      const changed = await setDefaultCostAndFillPreset({ presetId: preset.presetId, reason: defaultReason.trim() });
      setDefaultReason("");
      return `${changed.name} is now the host default. Runs that do not choose a preset use it.`;
    });
  }

  return (
    <Card id={COST_AND_FILL_PRESETS_SECTION_ID} className="scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Coins className="h-4 w-4 text-primary" aria-hidden="true" />
          Cost and fill presets
        </CardTitle>
        <CardDescription>
          Commission, slippage, market impact, volume cap and fill timing for simulated runs on this host.
          Each change adds a version with a reason; runs record the version they used, so earlier results stay explainable.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        {state.status === "loading" ? <p role="status" className="text-sm text-muted-foreground">Loading presets…</p> : null}
        {state.status === "error" ? <p role="alert" className="text-sm text-destructive">{state.message}</p> : null}
        {catalog ? (
          <>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <p className="text-sm text-muted-foreground">
                {catalog.presets.length} {catalog.presets.length === 1 ? "preset" : "presets"}. Select one to see its history.
              </p>
              <Button type="button" variant="outline" disabled={busy || mode !== null} onClick={startCreate}>New preset</Button>
            </div>
            <DenseDataTable
              ariaLabel="Cost and fill presets"
              caption={null}
              columns={columns}
              rows={catalog.presets}
              getRowId={preset => preset.presetId}
              getRowAriaLabel={preset => preset.name}
              getRowSelectAriaLabel={preset => `Show ${preset.name}`}
              onRowSelect={preset => { setSelectedId(preset.presetId); resetFeedback(); }}
              selectedRowId={selectedId}
              emptyText="No presets."
              maxVisibleRows={null}
              tableClassName="min-w-[44rem]"
            />
          </>
        ) : null}
        {message ? <p role="status" className="text-sm">{message}</p> : null}
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before saving" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {mode && form ? (
          <PresetEditorForm
            mode={mode}
            presetName={mode.kind === "revise" ? catalog?.presets.find(preset => preset.presetId === mode.presetId)?.name ?? "" : ""}
            form={form}
            onFormChange={setForm}
            name={name}
            onNameChange={setName}
            reason={reason}
            onReasonChange={setReason}
            busy={busy}
            onSubmit={submit}
            onCancel={cancel}
          />
        ) : selected ? (
          <PresetDetail
            preset={selected}
            busy={busy}
            defaultReason={defaultReason}
            onDefaultReasonChange={setDefaultReason}
            onRevise={() => startRevise(selected)}
            onMakeDefault={() => makeDefault(selected)}
          />
        ) : null}
      </CardContent>
    </Card>
  );
}

function PresetDetail({ preset, busy, defaultReason, onDefaultReasonChange, onRevise, onMakeDefault }: {
  preset: CostAndFillPreset;
  busy: boolean;
  defaultReason: string;
  onDefaultReasonChange: (value: string) => void;
  onRevise: () => void;
  onMakeDefault: () => void;
}) {
  const settings = preset.current.settings;
  return (
    <section aria-label={`${preset.name} details`} className="space-y-3 rounded-md border border-border/70 p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold">{preset.name}, version {preset.current.version}</h3>
        <Button type="button" variant="secondary" disabled={busy} onClick={onRevise}>Revise preset</Button>
      </div>
      <dl className="grid gap-2 text-sm sm:grid-cols-2">
        <div><dt className="text-muted-foreground">Commission</dt><dd>{formatCommission(settings)}</dd></div>
        <div><dt className="text-muted-foreground">Slippage</dt><dd>{settings.slippageBasisPoints} bps</dd></div>
        <div><dt className="text-muted-foreground">Market impact coefficient</dt><dd>{settings.marketImpactCoefficient}</dd></div>
        <div><dt className="text-muted-foreground">Volume cap</dt><dd>{formatParticipation(settings.maxParticipationRate)}</dd></div>
        <div className="sm:col-span-2">
          <dt className="text-muted-foreground">Fill timing</dt>
          <dd>{humanizeEnumName(settings.fillTiming)}, {humanizeEnumName(settings.fillConservatism).toLowerCase()} limit and stop fills</dd>
        </div>
      </dl>
      {preset.isDefault ? (
        <p className="text-xs text-muted-foreground">Runs that do not choose a preset use this one.</p>
      ) : (
        <div className="flex flex-wrap items-end gap-2">
          <label className="grid min-w-[16rem] flex-1 gap-1 text-sm">
            Reason for making this the host default
            <Input value={defaultReason} onChange={event => onDefaultReasonChange(event.target.value)} disabled={busy} />
          </label>
          <Button type="button" variant="outline" disabled={busy} onClick={onMakeDefault}>Make host default</Button>
        </div>
      )}
      <div>
        <h4 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Version history</h4>
        <ol aria-label={`${preset.name} version history`} className="mt-1 space-y-1 text-xs">
          {preset.history.map(version => (
            <li key={version.version}>
              Version {version.version}: {changedAt(version.changedAtUtc)} by {version.changedBy}. {version.reason}
              <span className="text-muted-foreground"> · {formatCommission(version.settings)}, {version.settings.slippageBasisPoints} bps slippage</span>
            </li>
          ))}
        </ol>
      </div>
    </section>
  );
}

function PresetEditorForm({ mode, presetName, form, onFormChange, name, onNameChange, reason, onReasonChange, busy, onSubmit, onCancel }: {
  mode: NonNullable<EditorMode>;
  presetName: string;
  form: CostAndFillPresetForm;
  onFormChange: (form: CostAndFillPresetForm) => void;
  name: string;
  onNameChange: (value: string) => void;
  reason: string;
  onReasonChange: (value: string) => void;
  busy: boolean;
  onSubmit: (event: FormEvent<HTMLFormElement>) => void;
  onCancel: () => void;
}) {
  const field = (key: keyof CostAndFillPresetForm) => ({
    value: form[key],
    disabled: busy,
    onChange: (event: { target: { value: string } }) => onFormChange({ ...form, [key]: event.target.value })
  });
  const rateLabel = form.commissionKind === "Percentage" ? "Commission rate (bps of notional)"
    : form.commissionKind === "Free" ? "Commission rate (unused)"
    : "Commission rate ($ per share)";
  const title = mode.kind === "create" ? "New preset" : `Revise ${presetName}`;

  return (
    <form aria-label={title} onSubmit={onSubmit} className="space-y-3 rounded-md border border-border/70 p-3">
      <h3 className="text-sm font-semibold">{title}</h3>
      <div className="grid gap-3 sm:grid-cols-2">
        {mode.kind === "create" ? (
          <label className="grid gap-1 text-sm sm:col-span-2">
            Name
            <Input value={name} onChange={event => onNameChange(event.target.value)} disabled={busy} />
          </label>
        ) : null}
        <label className="grid gap-1 text-sm">
          Commission type
          <Select {...field("commissionKind")}>
            {COMMISSION_KIND_OPTIONS.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-sm">{rateLabel}<Input inputMode="decimal" {...field("commissionRate")} /></label>
        <label className="grid gap-1 text-sm">Commission minimum ($)<Input inputMode="decimal" {...field("commissionMinimum")} /></label>
        <label className="grid gap-1 text-sm">Commission maximum ($, blank for no cap)<Input inputMode="decimal" {...field("commissionMaximum")} /></label>
        <label className="grid gap-1 text-sm">Slippage (bps)<Input inputMode="decimal" {...field("slippageBasisPoints")} /></label>
        <label className="grid gap-1 text-sm">Market impact coefficient<Input inputMode="decimal" {...field("marketImpactCoefficient")} /></label>
        <label className="grid gap-1 text-sm">Volume cap (% of bar volume, 0 for none)<Input inputMode="decimal" {...field("volumeCapPercent")} /></label>
        <label className="grid gap-1 text-sm">
          Fill timing
          <Select {...field("fillTiming")}>
            {FILL_TIMING_OPTIONS.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-sm sm:col-span-2">
          Limit and stop fills
          <Select {...field("fillConservatism")}>
            {FILL_CONSERVATISM_OPTIONS.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-sm sm:col-span-2">
          Reason for this change
          <Input value={reason} onChange={event => onReasonChange(event.target.value)} disabled={busy} />
        </label>
      </div>
      <div className="flex flex-wrap gap-2">
        <Button type="submit" disabled={busy}>{mode.kind === "create" ? "Create preset" : "Save new version"}</Button>
        <Button type="button" variant="outline" disabled={busy} onClick={onCancel}>Cancel</Button>
      </div>
    </form>
  );
}
