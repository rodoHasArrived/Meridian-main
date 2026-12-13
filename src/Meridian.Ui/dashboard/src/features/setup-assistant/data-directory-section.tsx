import { useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { StatusBadge } from "@/design-system/status";
import type { ApplySetupDataRootRequestDto, SetupDataRootApplyResultDto, SetupDataRootPreviewDto, SetupEnvironmentDto } from "@/types";
import { applyDataRootRequest, buildDataDirectoryPreviewViewModel } from "./data-directory.view-model";

export interface DataDirectoryApi {
  preview: (proposedDataRoot: string) => Promise<SetupDataRootPreviewDto>;
  apply: (request: ApplySetupDataRootRequestDto) => Promise<SetupDataRootApplyResultDto>;
}

/**
 * Change the local data directory. A preview is read-only and lists what the change does and
 * does not do; saving is a separate, explicit step that the host re-checks. Saving never moves
 * data, and the running host keeps its current directory until it restarts.
 */
export function DataDirectorySection({ environment, labels, api, onSaved }: {
  environment: SetupEnvironmentDto;
  labels: Record<string, string>;
  api: DataDirectoryApi;
  onSaved: () => void;
}) {
  const inputId = useId();
  const hintId = useId();
  const [proposed, setProposed] = useState("");
  const [preview, setPreview] = useState<SetupDataRootPreviewDto | null>(null);
  const [acknowledged, setAcknowledged] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState<string | null>(null);

  async function runPreview(value = proposed, carriedError: string | null = null) {
    setBusy(true);
    setSaved(null);
    setAcknowledged(false);
    try {
      setPreview(await api.preview(value));
      setError(carriedError);
    } catch (reason: unknown) {
      // A failed preview must not leave an earlier one looking current.
      setPreview(null);
      setError(describeFailure(reason, "The preview could not be produced"));
    } finally {
      setBusy(false);
    }
  }

  async function save() {
    if (!preview) return;
    setBusy(true);
    try {
      const result = await api.apply(applyDataRootRequest(preview, acknowledged));
      setSaved(result.message);
      setPreview(null);
      setProposed("");
      setError(null);
      onSaved();
    } catch (reason: unknown) {
      if (isConfirmedRefusal(reason)) {
        const refused = `${describeFailure(reason, "The data directory was not saved")}. Nothing was changed; the preview below was refreshed.`;
        setError(refused);
        await runPreview(preview.proposedValue, refused);
        return;
      }
      // The host may have saved the change even though no usable response arrived. Reload the
      // saved setting and the preview from the host instead of claiming either outcome.
      const uncertain = `${describeFailure(reason, "The save could not be confirmed")}. The host's saved setting and the preview below were reloaded; check them before trying again.`;
      setError(uncertain);
      onSaved();
      await runPreview(preview.proposedValue, uncertain);
      return;
    } finally {
      setBusy(false);
    }
  }

  const vm = preview ? buildDataDirectoryPreviewViewModel(preview) : null;

  return (
    <section aria-label="Data directory" className="space-y-2 text-sm">
      <h3 className="font-medium">Data directory</h3>
      <dl className="grid gap-x-4 gap-y-1 text-xs sm:grid-cols-[12rem_minmax(0,1fr)]">
        <dt className="text-muted-foreground">Saved setting</dt>
        <dd className="break-all">{environment.dataRoot}</dd>
        <dt className="text-muted-foreground">In use by the running host</dt>
        <dd className="break-all">{environment.effectiveDataRoot ?? "Not reported by this host"}</dd>
      </dl>
      {environment.dataRootChangePendingRestart
        ? <p role="status" className="text-foreground">A data directory change is saved but not in effect. Restart the Meridian host to start using {environment.dataRoot}; data under the old directory was not moved.</p>
        : null}

      <form
        className="flex flex-wrap items-end gap-2"
        onSubmit={(event) => { event.preventDefault(); if (proposed.trim()) void runPreview(); }}
      >
        <div className="min-w-[14rem] flex-1 space-y-1">
          <label htmlFor={inputId} className="text-xs font-medium">New data directory</label>
          <Input
            id={inputId}
            aria-describedby={hintId}
            value={proposed}
            disabled={busy}
            placeholder="data-archive"
            onChange={(event) => { setProposed(event.target.value); setPreview(null); setSaved(null); }}
          />
        </div>
        <Button type="submit" size="sm" variant="outline" busy={busy && !preview} busyLabel="Previewing…" disabled={busy || !proposed.trim()}>
          Preview change
        </Button>
      </form>
      <p id={hintId} className="text-xs text-muted-foreground">
        A path relative to the configuration file's directory. Previewing changes nothing. An absolute location is set in the host configuration file by an administrator.
      </p>

      {error ? <p role="alert" className="text-destructive">{error}</p> : null}
      {saved ? <p role="status" className="text-foreground">{saved}</p> : null}

      {preview && vm ? (
        <div className="space-y-2" aria-live="polite">
          <div className="flex flex-wrap items-center gap-2">
            <StatusBadge status={vm.status.severity} label={vm.status.label} />
            <span>{preview.summary}</span>
          </div>
          <ul className="divide-y divide-border border-y border-border" aria-label="Data directory change consequences">
            {vm.findings.map(({ finding, presentation }) => (
              <li key={finding.id} className="grid gap-2 py-2 sm:grid-cols-[9rem_minmax(0,1fr)] sm:items-start">
                <StatusBadge status={presentation.severity} label={presentation.label} />
                <div className="space-y-1 text-muted-foreground">
                  <p className="break-words">{finding.detail}</p>
                  {finding.items.length > 0
                    ? <ul className="list-disc pl-5 text-xs">{finding.items.map((item) => <li key={item}><code>{item}</code></li>)}</ul>
                    : null}
                </div>
              </li>
            ))}
          </ul>
          {preview.affectedCapabilityIds.length > 0
            ? <p className="text-xs text-muted-foreground">Capabilities that use the data directory: {preview.affectedCapabilityIds.map((id) => labels[id] ?? id).join(", ")}.</p>
            : null}
          {vm.canSave ? (
            <div className="space-y-2">
              {vm.needsAcknowledgement ? (
                <Checkbox
                  checked={acknowledged}
                  disabled={busy}
                  onCheckedChange={setAcknowledged}
                  label="I have reviewed the consequences above"
                  hint="Existing data is not moved, and the change takes effect only after the host restarts."
                />
              ) : null}
              <Button size="sm" busy={busy} busyLabel="Saving…" disabled={busy || (vm.needsAcknowledgement && !acknowledged)} onClick={() => void save()}>
                Save data directory
              </Button>
            </div>
          ) : null}
        </div>
      ) : null}
    </section>
  );
}

/** A 4xx response is the host's answer: the save was refused and the configuration is unchanged. */
function isConfirmedRefusal(reason: unknown): boolean {
  const status = typeof reason === "object" && reason !== null ? (reason as { status?: unknown }).status : undefined;
  return typeof status === "number" && status >= 400 && status < 500;
}

function describeFailure(reason: unknown, fallback: string): string {
  const message = reason instanceof Error ? reason.message : "";
  if (/\b403\b|forbidden/i.test(message)) {
    return `${fallback}: changing the data directory requires the ModifyConfig permission`;
  }
  if (/\b401\b|authentication/i.test(message)) {
    return `${fallback}: sign in first`;
  }
  return message ? `${fallback}: ${message}` : fallback;
}
