import { useState } from "react";
import { reconcileStatementRun } from "@/lib/api/statement-run-detail.api";
import { StatementImportRows, StatementImportOutcomes } from "./statement-import-rows";
import { StatementInbox } from "./statement-inbox";
import { StatementPublicationHistory } from "./statement-publication-history";
import { ArrowRight, Plus, Trash2 } from "lucide-react";

import { Link, useLocation, useNavigate, useSearchParams } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { FileUpload } from "@/components/ui/file-upload";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PanelSurface } from "@/components/ui/panel-surface";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TabPanel, Tabs } from "@/components/ui/tabs";
import { cn } from "@/lib/utils";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import {
  useStatementImportPanelViewModel,
  type StatementImportPanelViewModel,
  type UseStatementImportPanelOptions
} from "@/screens/statement-import-panel.view-model";
import { FinancialBatchPanel } from "@/screens/financial-batch-panel";
import { StatementFetchPanel } from "@/screens/statement-fetch-panel";
import type { StatementFetchPanelServices } from "@/screens/statement-fetch-panel.view-model";
import { StatementImportPreviewDetails } from "@/screens/statement-import-preview";
import { StatementReportContinuation, StatementReportPage } from "./statement-import-panel.report";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";

export interface StatementImportPanelProps extends UseStatementImportPanelOptions {
  fetchServices?: Partial<StatementFetchPanelServices>;
}

export function StatementImportPanel(options: StatementImportPanelProps = {}) {
  const [search] = useSearchParams();
  return search.has("statementReport") ? <StatementReportPage search={search} /> : <StatementImportForm {...options} />;
}

function StatementImportForm(options: StatementImportPanelProps) {
  const viewModel = useStatementImportPanelViewModel(options);
  const [search] = useSearchParams();
  const location = useLocation();
  const navigate = useNavigate();
  const requestedMode = search.get("sourceMode");
  const sourceMode = requestedMode === "scheduled" || requestedMode === "batches" ? requestedMode : "file";
  const setSourceMode = (mode: string) => {
    const next = new URLSearchParams(search);
    if (mode === "file") next.delete("sourceMode"); else next.set("sourceMode", mode);
    navigate({ pathname: location.pathname, search: next.toString(), hash: location.hash });
  };

  return (
    <section className="flex flex-col gap-4" aria-label="Import statement">
      <PanelSurface className="p-4">
        <h2 className="text-base font-semibold text-foreground">Upload or fetch a statement</h2>
        <p className="mt-1 text-xs text-muted-foreground">
          Upload a bank, broker or custodian statement, or fetch it through a configured provider. Review the canonical
          mapping and confidence before records enter the reconciliation queue.
        </p>
      </PanelSurface>

      <Link className="text-sm text-primary underline" to={{ pathname: "/data/import/start", search: search.toString() }}>Choose another import type</Link>
      <h2 className="sr-only">Statement import workflow</h2>
      {viewModel.loadError ? (
        <ErrorBanner title="Statement connector library failed to load" error={viewModel.loadError} />
      ) : null}
      <Tabs
        aria-label="Statement import source"
        value={sourceMode}
        onValueChange={setSourceMode}
        tabs={[
          { id: "file", label: "File upload" },
          { id: "scheduled", label: "Scheduled fetch" },
          { id: "batches", label: "Period batches" }
        ]}
      >
        <TabPanel>
          {viewModel.commitBusy ? <p role="status">Committing the reviewed import. Source, scope, mapping, and row decisions are locked until the result is known.</p> : null}
          <fieldset disabled={viewModel.commitBusy} className="min-w-0"><legend className="sr-only">Reviewed statement import</legend>
          <div className="flex flex-col gap-4">
            <StatementInbox viewModel={viewModel} />
            {viewModel.selectedFile && "deliveryId" in viewModel.selectedFile ? (
              <StatusBanner tone="info" title={viewModel.selectedFile.name}
                detail={viewModel.previewBusy ? "Checking retained rows…" : viewModel.selectedFile.recovery
                  ? "The account, period and review decisions are fixed for this retry."
                  : "The source account and mapping are fixed. Enter the reporting period to review the rows."} />
            ) : <SourceSection viewModel={viewModel} />}
            {viewModel.previewError ? (
              <ErrorBanner title="Statement preview failed" error={viewModel.previewError} />
            ) : null}
            {viewModel.preview ? (
              <StatementImportPreviewDetails
                preview={viewModel.preview}
                selectedKind={viewModel.selectedKind}
                onSelectKind={viewModel.selectKind}
              />
            ) : null}
            {viewModel.preview ? <StatementImportRows completeDelivery={Boolean(viewModel.selectedFile && "deliveryId" in viewModel.selectedFile)} key={viewModel.preview.reviewId ?? "legacy"} preview={viewModel.preview} decisions={viewModel.rowDispositions} onChange={viewModel.setRowDisposition} disabled={viewModel.commitBusy || viewModel.previewBusy || Boolean(viewModel.selectedFile && "deliveryId" in viewModel.selectedFile && viewModel.selectedFile.recovery)} /> : null}
            <ProfileEditorSection viewModel={viewModel} />
            <CommitSection viewModel={viewModel} />
            {viewModel.accounts.some(account => account.accountId === viewModel.commitForm.fundAccountId && account.supportsBankPublication) &&
              <StatementPublicationHistory key={viewModel.commitForm.fundAccountId} accountId={viewModel.commitForm.fundAccountId} />}
          </div>
          </fieldset>
        </TabPanel>
        <TabPanel>
          {sourceMode === "scheduled" && viewModel.loading ? (
            <StatusBanner
              tone="info"
              title="Loading statement connectors"
              detail="Checking the connector catalog for remote-fetch support."
            />
          ) : null}
          {sourceMode === "scheduled" && !viewModel.loading ? (
            <StatementFetchPanel
              accounts={viewModel.accounts}
              connectors={viewModel.connectors}
              profiles={viewModel.profiles}
              services={options.fetchServices}
            />
          ) : null}
        </TabPanel>
        <TabPanel>
          {sourceMode === "batches" && (viewModel.loading
            ? <p role="status">Loading statement accounts and connectors…</p>
            : <FinancialBatchPanel accounts={viewModel.accounts} connectors={viewModel.connectors} profiles={viewModel.profiles} />)}
        </TabPanel>
      </Tabs>
    </section>
  );
}

function ErrorBanner({ title, error }: { title: string; error: ApiErrorDisplay }) {
  return (
    <StatusBanner
      tone="danger"
      title={title}
      detail={[error.summary, ...error.details].join(" ")}
    />
  );
}

function SourceSection({ viewModel }: { viewModel: StatementImportPanelViewModel }) {
  return (
    <Card>
      <CardHeader>
        <CardTitle>Statement source</CardTitle>
        <CardDescription>
          Drop a statement file and complete the commit details below — Meridian previews the file against that
          fund account and period. Pinning a connector or mapping profile is optional; changing the mapping profile
          re-runs the preview automatically.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <FileUpload
          label="Statement file"
          multiple={false}
          accept={viewModel.fileAccept}
          disabled={viewModel.loading}
          onFilesSelected={(files) => viewModel.selectFile(files[0] ?? null)}
        />
        <div className="grid gap-4 sm:grid-cols-2">
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-import-connector">Connector</Label>
            <Select
              id="statement-import-connector"
              value={viewModel.selectedConnectorId}
              disabled={viewModel.loading}
              onChange={(event) => viewModel.selectConnector(event.target.value)}
            >
              <option value="">Auto-detect connector</option>
              {viewModel.connectors.map((connector) => (
                <option key={connector.connectorId} value={connector.connectorId}>
                  {connector.displayName}
                </option>
              ))}
            </Select>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-import-profile">Mapping profile</Label>
            <Select
              id="statement-import-profile"
              value={viewModel.selectedProfileId}
              disabled={viewModel.loading}
              onChange={(event) => viewModel.selectProfile(event.target.value)}
            >
              <option value="">Auto-select profile</option>
              {viewModel.profiles.map((profile) => (
                <option key={profile.profileId} value={profile.profileId}>
                  {profile.displayName}
                  {profile.isBuiltIn ? " (built-in)" : ""}
                </option>
              ))}
            </Select>
          </div>
        </div>
        {viewModel.previewRequirements.blocked ? (
          <StatusBanner
            tone="warning"
            title={viewModel.previewRequirements.title}
            detail={viewModel.previewRequirements.detail}
          />
        ) : null}
        <div className="flex flex-wrap items-center gap-2">
          <Button
            type="button"
            size="sm"
            variant="outline"
            disabled={!viewModel.selectedProfileId}
            disabledReason="Select a mapping profile first."
            onClick={() => viewModel.editProfile(viewModel.selectedProfileId)}
          >
            Edit mapping profile
          </Button>
          {viewModel.previewBusy ? (
            <span role="status" className="text-xs text-muted-foreground">Previewing statement…</span>
          ) : null}
        </div>
        {viewModel.preview && viewModel.preview.profileSuggestions.length > 0 ? (
          <div className="flex flex-col gap-1.5">
            <span className="text-xs font-medium uppercase tracking-[0.14em] text-muted-foreground">
              Suggested profiles
            </span>
            <ul className="flex flex-wrap gap-2" aria-label="Suggested mapping profiles">
              {viewModel.preview.profileSuggestions.map((suggestion) => (
                <li key={suggestion.profileId}>
                  <button
                    type="button"
                    className={cn(
                      "inline-flex items-center gap-1.5 rounded-[2px] border border-primary/40 bg-primary/10 px-2.5 py-1",
                      "font-mono text-xs font-semibold uppercase tracking-[0.14em] text-primary transition-colors",
                      "hover:bg-primary/20 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
                    )}
                    aria-label={`Apply suggested profile ${suggestion.displayName}, score ${Math.round(suggestion.score * 100)} percent`}
                    onClick={() => viewModel.applyProfileSuggestion(suggestion.profileId)}
                  >
                    {suggestion.displayName}
                    <span aria-hidden="true">{Math.round(suggestion.score * 100)}%</span>
                  </button>
                </li>
              ))}
            </ul>
          </div>
        ) : null}
      </CardContent>
    </Card>
  );
}

function ProfileEditorSection({ viewModel }: { viewModel: StatementImportPanelViewModel }) {
  const draft = viewModel.profileDraft;
  if (!draft) {
    return null;
  }

  const readOnly = draft.isBuiltIn;

  return (
    <Card>
      <CardHeader>
        <CardTitle>Mapping profile editor</CardTitle>
        <CardDescription>
          {readOnly
            ? `${draft.displayName} is a built-in profile. Clone it to make an editable copy.`
            : "Adjust field mappings, aliases, and activity codes, then save to re-run the preview."}
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {viewModel.profileSaveError ? (
          <ErrorBanner title="Saving the mapping profile failed" error={viewModel.profileSaveError} />
        ) : null}
        {viewModel.profileDraftError ? (
          <StatusBanner tone="warning" title="Profile draft needs attention" detail={viewModel.profileDraftError} />
        ) : null}
        {viewModel.profileSaveMessage ? (
          <StatusBanner tone="success" title="Mapping profile saved" detail={viewModel.profileSaveMessage} />
        ) : null}

        <div className="grid gap-4 sm:grid-cols-2">
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-profile-id">Profile id</Label>
            <Input
              id="statement-profile-id"
              value={draft.profileId}
              disabled={readOnly || !draft.isClone}
              onChange={(event) => viewModel.updateProfileDraft({ profileId: event.target.value })}
            />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-profile-display-name">Display name</Label>
            <Input
              id="statement-profile-display-name"
              value={draft.displayName}
              disabled={readOnly}
              onChange={(event) => viewModel.updateProfileDraft({ displayName: event.target.value })}
            />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-profile-delimiter">CSV delimiter</Label>
            <Input
              id="statement-profile-delimiter"
              value={draft.csvDelimiter}
              maxLength={1}
              disabled={readOnly}
              onChange={(event) => viewModel.updateProfileDraft({ csvDelimiter: event.target.value })}
            />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-profile-date-formats">Date formats (comma separated)</Label>
            <Input
              id="statement-profile-date-formats"
              value={draft.dateFormatsText}
              disabled={readOnly}
              onChange={(event) => viewModel.updateProfileDraft({ dateFormatsText: event.target.value })}
            />
          </div>
        </div>

        {draft.bank && <fieldset className="grid gap-3 md:grid-cols-2" disabled={readOnly}>
          <legend className="font-medium">Bank CSV conventions</legend>
          <p className="text-sm text-muted-foreground md:col-span-2">Increase the version when changing a saved mapping. Map a signed cash amount or separate debit and credit columns with positive values.</p>
          <label className="space-y-1">Quote character
            <Input value={draft.csvQuote} maxLength={1}
              onChange={event => viewModel.updateProfileDraft({ csvQuote: event.target.value })} />
          </label>
          <label className="space-y-1">Mapping version
            <Input type="number" min={1} step={1} value={draft.bank.version}
              onChange={event => viewModel.updateProfileDraft({ bank: { ...draft.bank!, version: Number(event.target.value) } })} />
          </label>
          <label className="space-y-1">Number and date culture
            <Input placeholder="Invariant" value={draft.culture}
              onChange={event => viewModel.updateProfileDraft({ culture: event.target.value })} />
          </label>
          <label className="space-y-1">File encoding
            <Select value={draft.bank.encoding}
              onChange={event => viewModel.updateProfileDraft({ bank: { ...draft.bank!, encoding: event.target.value } })}>
              <option value="utf-8">UTF-8</option>
              <option value="utf-16le">UTF-16 LE</option>
              <option value="utf-16be">UTF-16 BE</option>
              <option value="iso-8859-1">Latin-1</option>
            </Select>
          </label>
          <label className="space-y-1">Signed amounts
            <Select value={draft.bank.signConvention}
              onChange={event => viewModel.updateProfileDraft({ bank: { ...draft.bank!, signConvention: event.target.value } })}>
              <option value="CreditPositive">Credits are positive</option>
              <option value="DebitPositive">Debits are positive</option>
            </Select>
          </label>
        </fieldset>}
        <fieldset className="flex flex-col gap-2 border-0 p-0">
          <legend className="text-xs font-medium uppercase tracking-[0.14em] text-muted-foreground">
            Field mappings
          </legend>
          {draft.fields.map((field, index) => (
            <div key={index} className="grid items-end gap-2 sm:grid-cols-[1fr_1fr_1fr_auto_auto]">
              <div className="flex flex-col gap-1">
                <Label htmlFor={`statement-profile-field-canonical-${index}`}>Canonical field</Label>
                <Input
                  id={`statement-profile-field-canonical-${index}`}
                  value={field.canonicalField}
                  disabled={readOnly}
                  onChange={(event) => viewModel.updateProfileDraftField(index, { canonicalField: event.target.value })}
                />
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor={`statement-profile-field-source-${index}`}>Source column</Label>
                <Input
                  id={`statement-profile-field-source-${index}`}
                  value={field.sourceColumn}
                  disabled={readOnly}
                  onChange={(event) => viewModel.updateProfileDraftField(index, { sourceColumn: event.target.value })}
                />
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor={`statement-profile-field-aliases-${index}`}>Aliases (comma separated)</Label>
                <Input
                  id={`statement-profile-field-aliases-${index}`}
                  value={field.aliasesText}
                  disabled={readOnly}
                  onChange={(event) => viewModel.updateProfileDraftField(index, { aliasesText: event.target.value })}
                />
              </div>
              <Checkbox
                label="Required"
                checked={field.required}
                disabled={readOnly}
                onCheckedChange={(checked) => viewModel.updateProfileDraftField(index, { required: checked })}
              />
              <Button
                type="button"
                size="icon"
                variant="ghost"
                aria-label={`Remove field mapping ${field.canonicalField || index + 1}`}
                disabled={readOnly}
                onClick={() => viewModel.removeProfileDraftField(index)}
              >
                <Trash2 className="h-4 w-4" aria-hidden="true" />
              </Button>
            </div>
          ))}
          <div>
            <Button type="button" size="sm" variant="outline" disabled={readOnly} onClick={viewModel.addProfileDraftField}>
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Add field mapping
            </Button>
          </div>
        </fieldset>

        <fieldset className="flex flex-col gap-2 border-0 p-0">
          <legend className="text-xs font-medium uppercase tracking-[0.14em] text-muted-foreground">
            Activity codes
          </legend>
          {draft.activityCodes.map((code, index) => (
            <div key={index} className="grid items-end gap-2 sm:grid-cols-[1fr_1fr_auto]">
              <div className="flex flex-col gap-1">
                <Label htmlFor={`statement-profile-activity-source-${index}`}>Source code</Label>
                <Input
                  id={`statement-profile-activity-source-${index}`}
                  value={code.sourceCode}
                  disabled={readOnly}
                  onChange={(event) => viewModel.updateProfileDraftActivityCode(index, { sourceCode: event.target.value })}
                />
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor={`statement-profile-activity-canonical-${index}`}>Canonical activity type</Label>
                <Input
                  id={`statement-profile-activity-canonical-${index}`}
                  value={code.canonicalActivityType}
                  disabled={readOnly}
                  onChange={(event) =>
                    viewModel.updateProfileDraftActivityCode(index, { canonicalActivityType: event.target.value })}
                />
              </div>
              <Button
                type="button"
                size="icon"
                variant="ghost"
                aria-label={`Remove activity code ${code.sourceCode || index + 1}`}
                disabled={readOnly}
                onClick={() => viewModel.removeProfileDraftActivityCode(index)}
              >
                <Trash2 className="h-4 w-4" aria-hidden="true" />
              </Button>
            </div>
          ))}
          <div>
            <Button
              type="button"
              size="sm"
              variant="outline"
              disabled={readOnly}
              onClick={viewModel.addProfileDraftActivityCode}
            >
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Add activity code
            </Button>
          </div>
        </fieldset>

        <div className="flex flex-wrap items-center gap-2">
          <Button
            type="button"
            size="sm"
            disabled={readOnly}
            busy={viewModel.profileSaveBusy}
            busyLabel="Saving mapping profile…"
            disabledReason="Built-in profiles are read-only. Clone the profile to edit a copy."
            onClick={() => void viewModel.saveProfileDraft()}
          >
            Save profile
          </Button>
          <Button
            type="button"
            size="sm"
            variant="outline"
            onClick={() => viewModel.cloneProfile(draft.isClone ? viewModel.selectedProfileId : draft.profileId)}
          >
            Clone profile
          </Button>
          <Button type="button" size="sm" variant="ghost" onClick={viewModel.closeProfileEditor}>
            Close editor
          </Button>
        </div>
      </CardContent>
    </Card>
  );
}

function CommitSection({ viewModel }: { viewModel: StatementImportPanelViewModel }) {
  const errors = viewModel.commitFormErrors;
  const delivery = viewModel.selectedFile && "deliveryId" in viewModel.selectedFile ? viewModel.selectedFile : null;

  return (
    <Card>
      <CardHeader>
        <CardTitle>Commit import</CardTitle>
        <CardDescription>
          Attach the statement to a fund account and reporting period, then commit it into reconciliation.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {viewModel.commitError ? (
          <ErrorBanner title="Statement import commit failed" error={viewModel.commitError} />
        ) : null}
        {viewModel.accountsError ? (
          <ErrorBanner title="Fund accounts could not be loaded" error={viewModel.accountsError} />
        ) : null}
        {viewModel.preview?.quarantineToken && !viewModel.retryReviewId ? (
          <Checkbox
            label={`Quarantine ${viewModel.preview.quarantinedRows?.length} failed rows and commit ${viewModel.preview.recordCount} valid rows`}
            hint="This saves the valid rows in intake. No run or close evidence is created until the full statement is ready."
            checked={viewModel.quarantineConfirmed}
            onCheckedChange={viewModel.confirmQuarantine}
          />
        ) : viewModel.hasBlockingIssues ? (
          <StatusBanner
            tone="warning"
            title="Preview reported blocking errors"
            detail="Resolve the error-severity issues above before committing; the server rejects imports with blocking parse errors."
          />
        ) : null}

        <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-commit-source-kind">Source kind</Label>
            <Select
              id="statement-commit-source-kind"
              disabled={Boolean(viewModel.selectedFile && "deliveryId" in viewModel.selectedFile)}
              value={viewModel.commitForm.sourceKind}
              onChange={(event) => viewModel.updateCommitForm("sourceKind", event.target.value)}
            >
              <option value="broker">Broker</option>
              <option value="custodian">Custodian or bank</option>
            </Select>
          </div>
          <CommitField
            id="statement-commit-source-institution"
            readOnly={Boolean(viewModel.selectedFile && "deliveryId" in viewModel.selectedFile)}
            label="Source institution"
            value={viewModel.commitForm.sourceInstitution}
            error={errors.sourceInstitution}
            onChange={(value) => viewModel.updateCommitForm("sourceInstitution", value)}
          />
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="statement-commit-fund-account">Fund account</Label>
            <Select
              id="statement-commit-fund-account"
              value={viewModel.commitForm.fundAccountId}
              disabled={viewModel.accounts.length === 0 || Boolean(viewModel.selectedFile && "deliveryId" in viewModel.selectedFile)}
              aria-invalid={Boolean(errors.fundAccountId)}
              onChange={(event) => viewModel.updateCommitForm("fundAccountId", event.target.value)}
            >
              <option value="">{viewModel.accounts.length ? "Select a fund account" : "No authorized accounts available"}</option>
              {viewModel.accounts.map((account) => (
                <option key={account.accountId} value={account.accountId}>
                  {account.accountCode} · {account.institution}
                </option>
              ))}
            </Select>
          </div>
          <CommitField
            id="statement-commit-external-account"
            readOnly={Boolean(viewModel.selectedFile && "deliveryId" in viewModel.selectedFile)}
            label="External account"
            value={viewModel.commitForm.externalAccountId}
            error={errors.externalAccountId}
            onChange={(value) => viewModel.updateCommitForm("externalAccountId", value)}
          />
          <CommitField
            id="statement-commit-period-start"
            label="Period start"
            type="date"
            readOnly={Boolean(delivery?.recovery)}
            value={viewModel.commitForm.periodStart}
            error={errors.periodStart}
            onChange={(value) => viewModel.updateCommitForm("periodStart", value)}
          />
          <CommitField
            id="statement-commit-period-end"
            label="Period end"
            type="date"
            readOnly={Boolean(delivery?.recovery)}
            value={viewModel.commitForm.periodEnd}
            error={errors.periodEnd}
            onChange={(value) => viewModel.updateCommitForm("periodEnd", value)}
          />
        </div>

        {!delivery && viewModel.commitResult?.status !== "Quarantined" ? (
          <details>
            <summary className="cursor-pointer text-sm">Resume a saved quarantine</summary>
            <p className="my-2 text-xs text-muted-foreground">
              Upload the original file and use the same account and period. Enter the saved review ID to verify the repair.
            </p>
            <CommitField
              id="statement-commit-retry-review"
              label="Quarantine review ID"
              value={viewModel.commitForm.retryReviewId ?? ""}
              onChange={(value) => viewModel.updateCommitForm("retryReviewId", value)}
            />
          </details>
        ) : null}
        <div className="flex flex-wrap items-center gap-2">
          <Button
            type="button"
            disabled={!viewModel.canCommit}
            disabledReason={viewModel.commitDisabledReason ?? errors.file ?? "Preview the statement before committing."}
            busy={viewModel.commitBusy}
            busyLabel="Committing statement import…"
            onClick={() => void viewModel.commit()}
          >
            {viewModel.retryReviewId ? "Retry quarantined rows and run matching"
              : viewModel.preview?.quarantineToken ? "Commit valid rows" : "Commit statement import"}
          </Button>
        </div>

        <CommitResultPanel viewModel={viewModel} />
      </CardContent>
    </Card>
  );
}

function CommitField({
  readOnly,
  id,
  label,
  value,
  error,
  type = "text",
  onChange
}: {
  id: string;
  label: string;
  value: string;
  error?: string;
  type?: string;
  readOnly?: boolean;
  onChange: (value: string) => void;
}) {
  const errorId = `${id}-error`;
  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id}>{label}</Label>
      <Input
        id={id}
        type={type}
        readOnly={readOnly}
        value={value}
        error={Boolean(error)}
        aria-describedby={error ? errorId : undefined}
        onChange={(event) => onChange(event.target.value)}
      />
      {error ? (
        <p id={errorId} className="text-xs text-danger" role="alert">
          {error}
        </p>
      ) : null}
    </div>
  );
}

function CommitResultPanel({ viewModel }: { viewModel: StatementImportPanelViewModel }) {
  const result = viewModel.commitResult;
  if (!result) {
    return null;
  }

  if (result.status === "Quarantined") {
    return (
      <PanelSurface className="flex flex-col gap-3 p-4">
        <StatusBanner
          tone="warning"
          title={`${result.recordCount} rows accepted · ${result.quarantinedRows?.length} in quarantine`}
          detail={result.nextAction}
        />
        <p className="text-sm">Quarantined source lines {result.quarantinedRows?.join(", ")}</p>
        <p className="break-all text-xs">Keep this review ID to resume later <code>{result.reviewId}</code></p>
        <StatementImportOutcomes key={result.reviewId} result={result} />
      </PanelSurface>
    );
  }

  if (viewModel.commitOutcome === "duplicate") {
    return (
      <PanelSurface role="status" className="flex flex-col gap-3 p-4">
        <StatusBanner
          tone="warning"
          title="Duplicate statement detected"
          detail={`This statement was already imported as run ${result.runId}. No new records were committed. ${result.nextAction}`}
        />
        <StatementImportOutcomes key={`outcomes:${result.reviewId ?? result.runId}`} result={result} />
        <StatementReportContinuation key={`report:${result.runId}:${result.statementReconciliationReportWorkflowId ?? ""}`} result={result} form={viewModel.commitForm} />
        <TrustedCloseHandoff result={result} />
        <CommitResultActions result={result} />
        <MatchingPreview key={`matches:${result.runId}`} runId={result.runId} />
      </PanelSurface>
    );
  }

  return (
    <PanelSurface role="status" className="flex flex-col gap-3 p-4">
      <StatusBanner
        tone="success"
        title="Statement import committed"
        detail={`Run ${result.runId} committed ${result.recordCount} records with ${result.breakCount} breaks and ${result.caseCount} cases. ${result.nextAction}`}
      />
      <dl className="grid gap-2 text-xs sm:grid-cols-2">
        <div>
          <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">Retained source</dt>
          <dd className="font-mono">{result.retainedSourcePath}</dd>
        </div>
        <div>
          <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">Retained canonical</dt>
          <dd className="font-mono">{result.retainedCanonicalPath}</dd>
        </div>
        {result.evidenceVaultIdentity ? (
          <div>
            <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">Evidence vault</dt>
            <dd className="font-mono">{result.evidenceVaultIdentity.vaultId}</dd>
          </div>
        ) : null}
      </dl>
      {result.nextActions && result.nextActions.length > 0 ? (
        <ul className="flex flex-col gap-1 text-xs text-muted-foreground" aria-label="Statement import next actions">
          {result.nextActions.map((action) => (
            <li key={action}>{action}</li>
          ))}
        </ul>
      ) : null}
      <StatementImportOutcomes key={`outcomes:${result.reviewId ?? result.runId}`} result={result} />
      <CommitCaseLinks result={result} />
      <StatementReportContinuation key={`report:${result.runId}:${result.statementReconciliationReportWorkflowId ?? ""}`} result={result} form={viewModel.commitForm} />
      <TrustedCloseHandoff result={result} />
      <CommitResultActions result={result} />
      <MatchingPreview key={`matches:${result.runId}`} runId={result.runId} />
    </PanelSurface>
  );
}

function MatchingPreview({ runId }: { runId: string }) {
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<ApiErrorDisplay | null>(null);
  async function refresh() {
    if (busy) return;
    setBusy(true);
    setMessage(null);
    setError(null);
    try {
      const { matchingPreview } = await reconcileStatementRun(runId);
      setMessage(matchingPreview
        ? `Preview returned ${matchingPreview.matchCount} matches and ${matchingPreview.breakCount} breaks. ${matchingPreview.agreesWithRetainedRun ? "Results agree with" : "Results differ from"} the retained run.`
        : "The server returned the retained run without a fresh preview.");
    } catch (cause) {
      setError(describeApiError(cause, "Matching preview failed."));
    } finally {
      setBusy(false);
    }
  }
  return (
    <div className="flex flex-col items-start gap-2">
      <Button type="button" size="sm" variant="outline" busy={busy} busyLabel="Checking matches…" onClick={() => void refresh()}>
        Re-run matching
      </Button>
      <p className="text-xs text-muted-foreground">Preview current matches without changing the retained run.</p>
      {message ? <p role="status" className="text-sm">{message}</p> : null}
      {error ? <ErrorBanner title="Matching preview failed" error={error} /> : null}
    </div>
  );
}

function TrustedCloseHandoff({ result }: { result: StatementImportPanelViewModel["commitResult"] }) {
  const workflowId = result?.operationsWorkflowId?.trim();
  const scope = result?.accountingScope;
  if (!workflowId || !scope) {
    return (
      <StatusBanner
        role="alert"
        tone="warning"
        title="Trusted close workflow unavailable"
        detail="The receipt lacks an exact Operations Continuity workflow and accounting scope. Verify the import with an authorized operator before continuing to close."
      />
    );
  }

  const handoff = result?.closeHandoff;
  const complete = handoff != null && !!handoff.fundAccountId?.trim() && handoff.entityId?.trim()
    && Number.isSafeInteger(handoff.workflowVersion) && handoff.workflowVersion >= 0;
  const closeRoute = workstationRouteWithQuery(complete ? "accountingClose" : "accountingOperationsContinuity", {
    workflowId,
    ledgerBookId: scope.ledgerBookId,
    periodId: scope.accountingPeriodId,
    ...(complete ? {
      fundProfileId: scope.fundProfileId, fundAccountId: handoff.fundAccountId, entityId: handoff.entityId,
      workflowVersion: String(handoff.workflowVersion), asOfDate: scope.asOfDate, recordScope: "1"
    } : {})
  });

  return (
    <div
      className="flex flex-col gap-3 rounded-[2px] border border-success/40 bg-success/5 p-3"
      aria-label="Trusted close next step"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <div className="flex flex-wrap items-center gap-2">
            <p className="text-sm font-semibold text-foreground">Trusted close workflow ready</p>
            <Badge variant="success">Scoped</Badge>
          </div>
          <p className="mt-1 text-xs leading-5 text-muted-foreground">
            {complete
              ? "Review this account and period in Close. Current evidence is checked again before publication."
              : "Review the imported cases in Operations. Select the account and entity in Close to verify the full scope before publication."}
          </p>
        </div>
        <Button asChild size="sm">
          <Link
            to={closeRoute}
            aria-label={`Continue trusted close for accounting period ${scope.accountingPeriodId}`}
          >
            <span>Continue trusted close</span>
            <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
          </Link>
        </Button>
      </div>
      <dl className="grid gap-2 text-xs sm:grid-cols-2" aria-label="Trusted close scope">
        {complete && <>
          <div className="min-w-0"><dt>Account</dt><dd className="break-all font-mono">{handoff.fundAccountId}</dd></div>
          <div className="min-w-0"><dt>Entity</dt><dd className="break-all font-mono">{handoff.entityId}</dd></div>
        </>}
        <div className="min-w-0">
          <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">Fund profile</dt>
          <dd className="break-all font-mono text-foreground">{scope.fundProfileId}</dd>
        </div>
        <div className="min-w-0">
          <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">Ledger book</dt>
          <dd className="break-all font-mono text-foreground">{scope.ledgerBookId}</dd>
        </div>
        <div className="min-w-0">
          <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">Accounting period</dt>
          <dd className="break-all font-mono text-foreground">{scope.accountingPeriodId}</dd>
        </div>
        <div className="min-w-0">
          <dt className="font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">As of</dt>
          <dd className="font-mono text-foreground">{scope.asOfDate}</dd>
        </div>
      </dl>
    </div>
  );
}

function CommitCaseLinks({ result }: { result: StatementImportPanelViewModel["commitResult"] }) {
  const caseLinks = result ? resolveStatementCaseLinks(result) : [];
  if (!result || caseLinks.length === 0) {
    return null;
  }

  const visibleCaseLinks = caseLinks.slice(0, 5);
  const remainingCount = caseLinks.length - visibleCaseLinks.length;

  return (
    <div className="flex flex-col gap-2" aria-label="Statement import reconciliation cases">
      <span className="font-mono text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground">
        Reconciliation cases
      </span>
      <ul className="grid gap-2 sm:grid-cols-2">
        {visibleCaseLinks.map((caseLink) => (
          <li
            key={caseLink.caseId}
            className="flex min-w-0 flex-col gap-2 rounded-[2px] border border-border/70 bg-card/70 p-2 text-xs"
          >
            <div className="flex min-w-0 flex-wrap items-center gap-2">
              <span className="min-w-[10rem] flex-1 truncate font-medium text-foreground">{caseLink.label}</span>
              <Button asChild variant="outline" size="sm">
                <Link to={caseLink.route}>
                  <span className="max-w-[14rem] truncate font-mono text-xs">{caseLink.caseId}</span>
                  <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
                </Link>
              </Button>
              <Badge variant="outline">{caseLink.status}</Badge>
              <Badge variant={statementCasePriorityBadgeVariant(caseLink.priority)}>{caseLink.priority}</Badge>
            </div>
            <p className="line-clamp-2 text-muted-foreground">{caseLink.reason}</p>
            {caseLink.suggestedNextAction ? (
              <p className="line-clamp-2 text-muted-foreground">
                Next: {caseLink.suggestedNextAction}
              </p>
            ) : null}
          </li>
        ))}
      </ul>
      {remainingCount > 0 ? (
        <span className="text-xs text-muted-foreground">
          {remainingCount} more case{remainingCount === 1 ? "" : "s"} are available from the reconciliation queue.
        </span>
      ) : null}
    </div>
  );
}

interface ResolvedStatementCaseLink {
  caseId: string;
  breakId: string | null;
  route: string;
  label: string;
  status: string;
  priority: string;
  reason: string;
  suggestedNextAction: string;
}

function resolveStatementCaseLinks(
  result: NonNullable<StatementImportPanelViewModel["commitResult"]>
): ResolvedStatementCaseLink[] {
  const structuredLinks = (result.reconciliationCaseLinks ?? [])
    .map((link) => ({
      caseId: link.caseId?.trim() ?? "",
      breakId: link.breakId?.trim() || null,
      route: link.route?.trim() ?? "",
      label: link.label?.trim() ?? "",
      status: link.status?.trim() ?? "",
      priority: link.priority?.trim() ?? "",
      reason: link.reason?.trim() ?? "",
      suggestedNextAction: link.suggestedNextAction?.trim() ?? ""
    }))
    .filter((link) => link.caseId);

  if (structuredLinks.length > 0) {
    return dedupeCaseLinks(structuredLinks.map((link, index) => ({
      ...link,
      route: link.route || resolveStatementCaseRoute(result, link.caseId, index),
      label: link.label || `Reconciliation case ${link.caseId}`,
      status: link.status || "Open",
      priority: link.priority || "Normal",
      reason: link.reason || "Statement import created a reconciliation case.",
      suggestedNextAction: link.suggestedNextAction || "Review the linked statement evidence before disposition."
    })));
  }

  return dedupeCaseLinks((result.caseIds ?? [])
    .map((caseId, index) => {
      const trimmedCaseId = caseId.trim();
      if (!trimmedCaseId) {
        return null;
      }

      const breakId = trimmedCaseId.toLowerCase().startsWith("case:")
        ? trimmedCaseId.slice("case:".length).trim() || null
        : null;
      return {
        caseId: trimmedCaseId,
        breakId,
        route: resolveStatementCaseRoute(result, trimmedCaseId, index),
        label: `Reconciliation case ${trimmedCaseId}`,
        status: "Open",
        priority: "Normal",
        reason: "Statement import created a reconciliation case.",
        suggestedNextAction: "Review the linked statement evidence before disposition."
      };
    })
    .filter((link): link is ResolvedStatementCaseLink => Boolean(link)));
}

function dedupeCaseLinks(links: ResolvedStatementCaseLink[]) {
  const seen = new Set<string>();
  const deduped: ResolvedStatementCaseLink[] = [];
  for (const link of links) {
    const key = link.caseId.toLowerCase();
    if (seen.has(key)) {
      continue;
    }

    seen.add(key);
    deduped.push(link);
  }

  return deduped;
}

function statementCasePriorityBadgeVariant(priority: string): "outline" | "warning" | "danger" | "paper" {
  switch (priority.toLowerCase()) {
    case "critical":
      return "danger";
    case "high":
      return "warning";
    case "low":
      return "paper";
    default:
      return "outline";
  }
}

function CommitResultActions({ result }: { result: StatementImportPanelViewModel["commitResult"] }) {
  if (!result) {
    return null;
  }

  const evidenceRoute = result.evidenceWorkbenchRoute ?? WORKSTATION_ROUTE_CATALOG.reportingEvidence;
  const reconciliationRoute = result.reconciliationRoute ?? WORKSTATION_ROUTE_CATALOG.accountingReconciliationMatch;

  return (
    <div className="flex flex-wrap gap-2">
      <Button asChild variant="outline" size="sm">
        <Link to={evidenceRoute}>
          <span>Open Evidence Vault</span>
          <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
        </Link>
      </Button>
      <Button asChild variant="outline" size="sm">
        <Link to={reconciliationRoute}>
          <span>Open reconciliation queue</span>
          <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
        </Link>
      </Button>
    </div>
  );
}

function resolveStatementCaseRoute(
  result: NonNullable<StatementImportPanelViewModel["commitResult"]>,
  caseId: string,
  index: number
) {
  const explicitRoute = result.reconciliationCaseRoutes?.[index];
  if (explicitRoute && explicitRoute.trim()) {
    return explicitRoute;
  }

  const baseRoute = result.reconciliationRoute ?? WORKSTATION_ROUTE_CATALOG.accountingReconciliationMatch;
  const separator = baseRoute.includes("?") ? "&" : "?";
  const caseParam = `caseId=${encodeURIComponent(caseId)}`;
  const breakId = caseId.toLowerCase().startsWith("case:") ? caseId.slice("case:".length).trim() : "";
  return breakId
    ? `${baseRoute}${separator}${caseParam}&breakId=${encodeURIComponent(breakId)}`
    : `${baseRoute}${separator}${caseParam}`;
}
