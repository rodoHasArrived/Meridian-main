import { StatementFetchProgress } from "./statement-fetch-progress";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { ArrowRight, Play, Plus, Trash2 } from "lucide-react";
import { useEffect, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import type { ApiErrorDisplay } from "@/lib/api-errors";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { getStatementToleranceProfileCatalog } from "@/lib/api/statement-tolerance-profiles.api";
import {
  useStatementFetchPanelViewModel,
  type StatementFetchDraftField,
  type StatementFetchPanelServices
} from "@/screens/statement-fetch-panel.view-model";
import { StatementImportPreviewDetails } from "@/screens/statement-import-preview";
import type { StatementConnectorDescriptor, StatementImportAccount, StatementMappingProfile } from "@/types";
import { formatTimestamp as formatDisplayTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { narrowRowsWithFundScopeContext, useFundScopeNarrowingContext } from "@/lib/operating-scope/fund-scope-context";

export interface StatementFetchPanelProps {
  accounts: StatementImportAccount[];
  connectors: StatementConnectorDescriptor[];
  profiles: StatementMappingProfile[];
  services?: Partial<StatementFetchPanelServices>;
}

/** Profile ids the host knows, or null while unknown (the host still refuses an unknown id on save). */
function useKnownToleranceProfileIds(): string[] | null {
  const [ids, setIds] = useState<string[] | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    getStatementToleranceProfileCatalog({ signal: controller.signal })
      .then(catalog => { if (!controller.signal.aborted) setIds(catalog.profiles.map(profile => profile.profileId)); })
      .catch(() => { /* Suggestions are optional; saving is validated by the host. */ });
    return () => controller.abort();
  }, []);
  return ids;
}

export function StatementFetchPanel({ accounts, connectors, profiles, services }: StatementFetchPanelProps) {
  const viewModel = useStatementFetchPanelViewModel({ connectors, profiles, services });
  const knownToleranceProfiles = useKnownToleranceProfileIds();
  const toleranceProfileId = viewModel.draft.toleranceProfileId.trim().toLowerCase();
  const unknownToleranceProfile = knownToleranceProfiles !== null && toleranceProfileId !== ""
    && !knownToleranceProfiles.some(id => id.toLowerCase() === toleranceProfileId);

  if (viewModel.remoteConnectors.length === 0) {
    return (
      <StatusBanner
        tone="warning"
        title="No remote statement connector is available"
        detail="Configure a fetch-capable broker connection, such as Alpaca, or use the file upload path. Credentials stay in the existing provider vault."
      />
    );
  }

  return (
    <div className="flex flex-col gap-4">
      <Card>
        <CardHeader>
          <CardTitle>Remote statement preview and schedule</CardTitle>
          <CardDescription>
            Fetch broker or custodian activity through the existing provider connection, inspect the canonical mapping, then save a recurring schedule or run it now. No credentials are stored in this workflow.
          </CardDescription>
        </CardHeader>
        <CardContent className="flex flex-col gap-5">
          <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
            <FetchField label="Fetch connector" field="connectorId" error={viewModel.draftErrors.connectorId}>
              <Select
                id="statement-fetch-connector-id"
                value={viewModel.draft.connectorId}
                aria-invalid={Boolean(viewModel.draftErrors.connectorId)}
                aria-describedby={viewModel.draftErrors.connectorId ? "statement-fetch-connector-id-error" : undefined}
                onChange={(event) => viewModel.updateDraft("connectorId", event.target.value)}
              >
                {viewModel.remoteConnectors.map((connector) => (
                  <option key={connector.connectorId} value={connector.connectorId}>{connector.displayName}</option>
                ))}
              </Select>
            </FetchField>
            <FetchField label="External account" field="externalAccountId" error={viewModel.draftErrors.externalAccountId}>
              <Input
                id="statement-fetch-external-account-id"
                value={viewModel.draft.externalAccountId}
                aria-invalid={Boolean(viewModel.draftErrors.externalAccountId)}
                aria-describedby={viewModel.draftErrors.externalAccountId ? "statement-fetch-external-account-id-error" : undefined}
                onChange={(event) => viewModel.updateDraft("externalAccountId", event.target.value)}
                placeholder="PA3ALPACA01"
              />
            </FetchField>
            <FetchField label="Mapping profile" field="mappingProfileId">
              <Select
                id="statement-fetch-mapping-profile-id"
                value={viewModel.draft.mappingProfileId}
                onChange={(event) => viewModel.updateDraft("mappingProfileId", event.target.value)}
              >
                <option value="">Connector default</option>
                {viewModel.profiles.map((profile) => (
                  <option key={profile.profileId} value={profile.profileId}>
                    {profile.displayName}{profile.isBuiltIn ? " (built-in)" : ""}
                  </option>
                ))}
              </Select>
            </FetchField>
            <FetchField label="Fetch / ledger period start" field="sinceDate" error={viewModel.draftErrors.sinceDate}>
              <Input
                id="statement-fetch-since-date"
                type="date"
                value={viewModel.draft.sinceDate}
                aria-invalid={Boolean(viewModel.draftErrors.sinceDate)}
                aria-describedby={viewModel.draftErrors.sinceDate ? "statement-fetch-since-date-error" : undefined}
                onChange={(event) => viewModel.updateDraft("sinceDate", event.target.value)}
              />
            </FetchField>
            <FetchField label="Preview datasets" field="datasets">
              <Select
                id="statement-fetch-datasets"
                value={viewModel.draft.datasets}
                onChange={(event) => viewModel.updateDraft("datasets", event.target.value as "activity" | "positions" | "all")}
              >
                <option value="all">Activity and positions</option>
                <option value="activity">Account activity</option>
                <option value="positions">Current positions</option>
              </Select>
            </FetchField>
          </div>

          {viewModel.previewError ? <FetchError title="Remote statement preview failed" error={viewModel.previewError} /> : null}
          <div className="flex flex-wrap items-center gap-2">
            <Button
              type="button"
              busy={viewModel.previewBusy}
              busyLabel="Fetching preview…"
              disabled={!viewModel.canPreview}
              disabledReason={viewModel.previewDisabledReason ?? undefined}
              onClick={() => void viewModel.previewFetch()}
            >
              Preview remote statement
            </Button>
            <span className="text-xs text-muted-foreground">
              Preview is read-only. Only a saved schedule run commits records into reconciliation.
            </span>
          </div>

          <div className="border-t border-border pt-5">
            <div className="mb-4 flex flex-wrap items-start justify-between gap-3">
              <div>
                <h3 className="text-sm font-semibold">Schedule configuration</h3>
                <p className="text-xs text-muted-foreground">Leave schedule id blank to create a new schedule.</p>
              </div>
              <Button type="button" size="sm" variant="outline" onClick={viewModel.newSchedule}>
                <Plus className="size-3.5" aria-hidden="true" />
                New schedule
              </Button>
            </div>
            <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
              <FetchField label="Schedule id" field="scheduleId">
                <Input
                  id="statement-fetch-schedule-id"
                  value={viewModel.draft.scheduleId}
                  onChange={(event) => viewModel.updateDraft("scheduleId", event.target.value)}
                  placeholder="Generated when blank"
                />
              </FetchField>
              <FetchField label="Fund account" field="fundAccountId" error={viewModel.draftErrors.fundAccountId}>
                <Select
                  id="statement-fetch-fund-account-id"
                  disabled={accounts.length === 0}
                  value={viewModel.draft.fundAccountId}
                  aria-invalid={Boolean(viewModel.draftErrors.fundAccountId)}
                  aria-describedby={viewModel.draftErrors.fundAccountId ? "statement-fetch-fund-account-id-error" : undefined}
                  onChange={(event) => {
                    const account = accounts.find((entry) => entry.accountId === event.target.value);
                    viewModel.updateDraft("fundAccountId", event.target.value);
                    if (account) viewModel.updateDraft("sourceInstitution", account.institution);
                  }}
                >
                  <option value="">{accounts.length ? "Select a fund account" : "No authorized accounts available"}</option>
                  {accounts.map((account) => (
                    <option key={account.accountId} value={account.accountId}>{account.accountCode} · {account.institution}</option>
                  ))}
                </Select>
              </FetchField>
              <FetchField label="Source institution" field="sourceInstitution" error={viewModel.draftErrors.sourceInstitution}>
                <Input
                  id="statement-fetch-source-institution"
                  value={viewModel.draft.sourceInstitution}
                  aria-invalid={Boolean(viewModel.draftErrors.sourceInstitution)}
                  aria-describedby={viewModel.draftErrors.sourceInstitution ? "statement-fetch-source-institution-error" : undefined}
                  onChange={(event) => viewModel.updateDraft("sourceInstitution", event.target.value)}
                  placeholder="Alpaca"
                />
              </FetchField>
              <FetchField label="Statement source" field="sourceKind">
                <Select
                  id="statement-fetch-source-kind"
                  value={viewModel.draft.sourceKind}
                  onChange={(event) => viewModel.updateDraft("sourceKind", event.target.value as "broker" | "custodian")}
                >
                  <option value="broker">Broker</option>
                  <option value="custodian">Custodian</option>
                </Select>
              </FetchField>
              <FetchField label="Tolerance profile" field="toleranceProfileId">
                <Input
                  id="statement-fetch-tolerance-profile-id"
                  list="statement-fetch-tolerance-profile-options"
                  value={viewModel.draft.toleranceProfileId}
                  aria-describedby={unknownToleranceProfile ? "statement-fetch-tolerance-profile-hint" : undefined}
                  onChange={(event) => viewModel.updateDraft("toleranceProfileId", event.target.value)}
                />
                <datalist id="statement-fetch-tolerance-profile-options">
                  {(knownToleranceProfiles ?? []).map((id) => <option key={id} value={id} />)}
                </datalist>
                {unknownToleranceProfile ? (
                  <p id="statement-fetch-tolerance-profile-hint" className="text-xs text-warning">
                    No tolerance profile has this id. Saving is refused until it exists under Settings → Operations.
                  </p>
                ) : null}
              </FetchField>
              <FetchField label="Ledger period end" field="periodEnd" error={viewModel.draftErrors.periodEnd}>
                <Input
                  id="statement-fetch-period-end"
                  type="date"
                  value={viewModel.draft.periodEnd}
                  aria-invalid={Boolean(viewModel.draftErrors.periodEnd)}
                  aria-describedby={viewModel.draftErrors.periodEnd ? "statement-fetch-period-end-error" : undefined}
                  onChange={(event) => viewModel.updateDraft("periodEnd", event.target.value)}
                />
              </FetchField>
              <FetchField label="Cadence (hours)" field="cadenceHours" error={viewModel.draftErrors.cadenceHours}>
                <Input
                  id="statement-fetch-cadence-hours"
                  type="number"
                  min="1"
                  step="1"
                  value={viewModel.draft.cadenceHours}
                  aria-invalid={Boolean(viewModel.draftErrors.cadenceHours)}
                  aria-describedby={viewModel.draftErrors.cadenceHours ? "statement-fetch-cadence-hours-error" : undefined}
                  onChange={(event) => viewModel.updateDraft("cadenceHours", event.target.value)}
                />
              </FetchField>
              <div className="flex flex-col justify-end gap-2 pb-2">
                <Checkbox
                  id="statement-fetch-roll-forward"
                  checked={viewModel.draft.rollForward}
                  onCheckedChange={(checked) => viewModel.updateDraft("rollForward", checked)}
                  label="Move to the next period automatically"
                />
                <Checkbox
                  id="statement-fetch-enabled"
                  checked={viewModel.draft.enabled}
                  onCheckedChange={(checked) => viewModel.updateDraft("enabled", checked)}
                  label="Enable automatic fetches"
                />
              </div>
            </div>
          </div>

          {viewModel.saveError ? <FetchError title="Schedule save failed" error={viewModel.saveError} /> : null}
          {viewModel.saveMessage ? <StatusBanner tone="success" title="Statement fetch schedule saved" detail={viewModel.saveMessage} /> : null}
          <div>
            <Button
              type="button"
              busy={viewModel.saveBusy}
              busyLabel="Saving schedule…"
              disabled={!viewModel.canSave}
              disabledReason={viewModel.saveDisabledReason ?? undefined}
              onClick={() => void viewModel.saveSchedule()}
            >
              Save fetch schedule
            </Button>
          </div>
        </CardContent>
      </Card>

      {viewModel.preview ? (
        <StatementImportPreviewDetails
          preview={viewModel.preview}
          selectedKind={viewModel.selectedKind}
          onSelectKind={viewModel.selectKind}
        />
      ) : null}

      <StatementFetchSchedulesTable viewModel={viewModel} />
      <StatementFetchRunResult viewModel={viewModel} />
    </div>
  );
}

function FetchField({
  children,
  error,
  field,
  label
}: {
  children: ReactNode;
  error?: string;
  field: StatementFetchDraftField;
  label: string;
}) {
  const id = `statement-fetch-${toKebabCase(field)}`;
  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id}>{label}</Label>
      {children}
      {error ? <p id={`${id}-error`} className="text-xs text-danger" role="alert">{error}</p> : null}
    </div>
  );
}

function StatementFetchSchedulesTable({
  viewModel
}: {
  viewModel: ReturnType<typeof useStatementFetchPanelViewModel>;
}) {
  // Schedules narrowed to the scope's fund (or entity) when the organization graph places their
  // fund accounts; schedules it does not place are counted in the note, never hidden silently.
  const fundScope = narrowRowsWithFundScopeContext(
    useFundScopeNarrowingContext(),
    viewModel.schedules,
    (schedule) => schedule.fundAccountId,
    "statement fetch schedules"
  );
  const schedules = fundScope.rows;
  return (
    <Card>
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Saved statement fetch schedules</CardTitle>
            <CardDescription>Run a schedule now, edit its configuration, or remove it.</CardDescription>
          </div>
          <PanelReload reload={viewModel.refreshSchedules} failed={viewModel.loadError !== null} busy={viewModel.loading} what="saved statement fetch schedules" />
        </div>
      </CardHeader>
      <CardContent>
        {viewModel.loadError ? <FetchError title="Schedule list failed" error={viewModel.loadError} /> : null}
        {viewModel.runError ? <FetchError title="Scheduled statement run failed" error={viewModel.runError} /> : null}
        {viewModel.deleteError ? <FetchError title="Schedule delete failed" error={viewModel.deleteError} /> : null}
        {!viewModel.loading && viewModel.schedules.length === 0 ? (
          <StatusBanner
            tone="info"
            title="No schedules configured"
            detail="Complete the fetch and reconciliation fields above, then save the first statement schedule."
          />
        ) : null}
        {fundScope.note && !viewModel.loading && !viewModel.loadError ? (
          <p role="status" aria-label="Statement fetch schedules fund scope" data-narrowing={fundScope.status} className="mb-2 text-xs text-muted-foreground">
            {fundScope.note}
          </p>
        ) : null}
        {viewModel.schedules.length > 0 ? (
          <div className="overflow-x-auto">
            <TableWorkbench<(typeof viewModel.schedules)[number]> tableClassName={"w-full border-collapse text-xs"} maxVisibleRows={null}  workbenchId="accounting-statement-schedules" sourceKey={JSON.stringify(schedules)} rows={schedules} columns={[{id:"field-0",label:"Schedule",exportValue:schedule=>schedule.scheduleId,render:schedule=><>
                      <div className="font-mono font-semibold">{schedule.scheduleId}</div>
                      <div className="mt-1 flex flex-wrap gap-1.5">
                        <Badge variant={schedule.enabled ? "success" : "outline"}>{schedule.enabled ? "Enabled" : "Paused"}</Badge>
                        <Badge variant="paper">{schedule.connectorId}</Badge>
                        <Badge variant="outline" className="capitalize">{schedule.sourceKind}</Badge>
                      </div>
                    </>},
{id:"field-1",label:"Account",exportValue:schedule=>`${schedule.sourceInstitution}; ${schedule.externalAccountId}; ${schedule.fundAccountId}`,render:schedule=><>
                      <div>{schedule.sourceInstitution}</div>
                      <div className="font-mono text-muted-foreground">{schedule.externalAccountId}</div>
                      <div className="font-mono text-muted-foreground">{schedule.fundAccountId}</div>
                    </>},
{id:"field-2",label:"Cadence",exportValue:schedule=>schedule.cadenceHours,render:schedule=><>Every {schedule.cadenceHours}h</>},
{id:"field-3",label:"Last result",exportValue:schedule=>schedule.lastRunStatus,render:schedule=><>
                      <div>{schedule.lastRunStatus ?? "Not run"}</div>
                      <div className="font-mono text-xs text-muted-foreground">{formatTimestamp(schedule.lastRunAtUtc)}</div>
                      <StatementFetchProgress key={schedule.progress?.version} schedule={schedule} refresh={viewModel.refreshSchedules} />
                    </>},
{id:"field-4",label:"Next due",exportValue:schedule=>schedule.nextDueAtUtc,render:schedule=><>{formatTimestamp(schedule.nextDueAtUtc)}</>},
{id:"field-5",label:"Actions",render:schedule=><>
                      <div className="flex flex-wrap justify-end gap-1.5">
                        <Button
                          type="button"
                          size="sm"
                          variant="outline"
                          aria-label={`Edit schedule ${schedule.scheduleId}`}
                          onClick={() => viewModel.editSchedule(schedule)}
                        >
                          Edit
                        </Button>
                        <Button
                          type="button"
                          size="sm"
                          aria-label={`Run schedule ${schedule.scheduleId}`}
                          busy={viewModel.runBusyId === schedule.scheduleId}
                          busyLabel="Running…"
                          onClick={() => void viewModel.runSchedule(schedule.scheduleId)}
                        >
                          <Play className="size-3.5" aria-hidden="true" />
                          Run now
                        </Button>
                        <Button
                          type="button"
                          size="sm"
                          variant={viewModel.pendingDeleteScheduleId === schedule.scheduleId ? "destructive" : "ghost"}
                          aria-label={viewModel.pendingDeleteScheduleId === schedule.scheduleId
                            ? `Confirm delete schedule ${schedule.scheduleId}. This permanently removes the fetch schedule.`
                            : `Delete schedule ${schedule.scheduleId}`}
                          aria-describedby={viewModel.pendingDeleteScheduleId === schedule.scheduleId
                            ? `statement-fetch-delete-${schedule.scheduleId}-status`
                            : undefined}
                          busy={viewModel.deleteBusyId === schedule.scheduleId}
                          busyLabel="Deleting…"
                          onClick={() => void viewModel.deleteSchedule(schedule.scheduleId)}
                        >
                          <Trash2 className="size-3.5" aria-hidden="true" />
                          {viewModel.pendingDeleteScheduleId === schedule.scheduleId ? "Confirm delete" : "Delete"}
                        </Button>
                        {viewModel.pendingDeleteScheduleId === schedule.scheduleId ? (
                          <p
                            id={`statement-fetch-delete-${schedule.scheduleId}-status`}
                            role="status"
                            aria-label="Schedule deletion confirmation"
                            aria-live="polite"
                            className="basis-full text-right text-xs leading-4 text-warning"
                          >
                            Delete confirmation pending for {schedule.scheduleId}. Confirm delete permanently removes this schedule.
                          </p>
                        ) : null}
                      </div>
                    </>}]} getRowId={schedule=>schedule.scheduleId} getSearchText={schedule=>[schedule.scheduleId,schedule.sourceInstitution,schedule.externalAccountId,schedule.fundAccountId].join(" ")} completePopulation sourceDescription={fundScope.status === "applied"
              ? `Authorized persisted statement schedules under the chosen ${fundScope.dimension}; cadence is in hours and timestamps are in the display time zone.`
              : "Authorized persisted statement schedules; cadence is in hours and timestamps are in the display time zone."} ariaLabel="Statement fetch schedules" caption="Persisted remote statement fetch schedules and run status" emptyText={fundScope.status === "applied"
              ? `No statement schedules under the chosen ${fundScope.dimension}.`
              : "No statement schedules returned."} />
          </div>
        ) : null}
      </CardContent>
    </Card>
  );
}

function StatementFetchRunResult({
  viewModel
}: {
  viewModel: ReturnType<typeof useStatementFetchPanelViewModel>;
}) {
  const result = viewModel.runResult;
  if (!result) {
    return null;
  }

  const reconciliationRoute = result.reconciliationRoute ?? WORKSTATION_ROUTE_CATALOG.accountingReconciliationMatch;
  const evidenceRoute = result.evidenceWorkbenchRoute ?? WORKSTATION_ROUTE_CATALOG.reportingEvidence;
  return (
    <Card>
      <CardHeader>
        <CardTitle>{result.duplicate ? "Statement already imported" : "Scheduled statement imported"}</CardTitle>
        <CardDescription>
          Run {result.runId} {result.duplicate ? "matched retained evidence" : `committed ${result.recordCount} records`} with {result.breakCount} breaks and {result.caseCount} cases. {result.nextAction}
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-wrap gap-2">
        <Button asChild size="sm" variant="outline">
          <Link to={evidenceRoute}>
            Open Evidence Vault
            <ArrowRight className="size-3.5" aria-hidden="true" />
          </Link>
        </Button>
        <Button asChild size="sm">
          <Link to={reconciliationRoute}>
            Open reconciliation queue
            <ArrowRight className="size-3.5" aria-hidden="true" />
          </Link>
        </Button>
      </CardContent>
    </Card>
  );
}

function FetchError({ error, title }: { error: ApiErrorDisplay; title: string }) {
  const detail = [error.summary, ...error.details].filter(Boolean).join(" ");
  return <StatusBanner tone="danger" title={title} detail={detail} />;
}

function formatTimestamp(value: string | null): string {
  if (!value) {
    return VALUE_STATE_LABELS.unavailable;
  }
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : formatDisplayTimestamp(date);
}

function toKebabCase(value: string): string {
  return value.replace(/[A-Z]/g, (character) => `-${character.toLowerCase()}`);
}
