import type { StatementInput, StatementRecovery } from "@/types/statement-import.types";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  commitStatementImport,
  getStatementConnectors,
  getStatementImportAccounts,
  listStatementMappingProfiles,
  previewStatementImport,
  upsertStatementMappingProfile
} from "@/lib/api";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import { ACTIVATION_OUTCOME_KEYS, recordActivationOutcome } from "@/lib/first-run/activation";
import type {
  StatementColumnConfidence,
  StatementConnectorDescriptor,
  StatementImportAccount,
  StatementImportCommitResult,
  StatementImportIssue,
  StatementImportPreview,
  StatementImportRowDisposition,
  StatementImportSourceKind,
  StatementKindSummary,
  StatementMappingProfile
} from "@/types";

export const STATEMENT_FORMAT_DRIFT_ISSUE_CODE = "FORMAT_DRIFT";

export interface StatementImportPanelServices {
  getConnectors: typeof getStatementConnectors;
  getAccounts: typeof getStatementImportAccounts;
  listMappingProfiles: typeof listStatementMappingProfiles;
  upsertMappingProfile: typeof upsertStatementMappingProfile;
  previewImport: typeof previewStatementImport;
  commitImport: typeof commitStatementImport;
}

const DEFAULT_SERVICES: StatementImportPanelServices = {
  getConnectors: getStatementConnectors,
  getAccounts: getStatementImportAccounts,
  listMappingProfiles: listStatementMappingProfiles,
  upsertMappingProfile: upsertStatementMappingProfile,
  previewImport: previewStatementImport,
  commitImport: commitStatementImport
};

export interface StatementImportCommitFormState {
  sourceKind: StatementImportSourceKind;
  sourceInstitution: string;
  fundAccountId: string;
  externalAccountId: string;
  periodStart: string;
  periodEnd: string;
  toleranceProfileId: string;
  retryReviewId?: string;
}

export type StatementImportCommitFormField = keyof StatementImportCommitFormState;

export const DEFAULT_STATEMENT_IMPORT_COMMIT_FORM: StatementImportCommitFormState = {
  sourceKind: "broker",
  sourceInstitution: "",
  fundAccountId: "",
  externalAccountId: "",
  periodStart: "",
  periodEnd: "",
  toleranceProfileId: ""
};

export type StatementImportCommitFormErrors = Partial<Record<StatementImportCommitFormField | "file", string>>;

const ISO_DATE_PATTERN = /^\d{4}-\d{2}-\d{2}$/;
const STATEMENT_IMPORT_PREVIEW_DEBOUNCE_MS = 200;

export function validateStatementImportCommitForm(
  form: StatementImportCommitFormState,
  file: StatementInput | null
): StatementImportCommitFormErrors {
  const errors: StatementImportCommitFormErrors = {};
  if (!file) {
    errors.file = "Select a statement file before committing the import.";
  }

  if (!form.sourceInstitution.trim()) {
    errors.sourceInstitution = "Source institution is required.";
  }

  if (!form.fundAccountId.trim()) {
    errors.fundAccountId = "Fund account is required.";
  }

  if (!form.externalAccountId.trim()) {
    errors.externalAccountId = "External account is required.";
  }

  if (!ISO_DATE_PATTERN.test(form.periodStart.trim())) {
    errors.periodStart = "Period start must be a YYYY-MM-DD date.";
  }

  if (!ISO_DATE_PATTERN.test(form.periodEnd.trim())) {
    errors.periodEnd = "Period end must be a YYYY-MM-DD date.";
  }

  if (!errors.periodStart && !errors.periodEnd && form.periodStart.trim() > form.periodEnd.trim()) {
    errors.periodEnd = "Period end must be on or after period start.";
  }

  return errors;
}

/** Human labels for the commit fields, so blocked-preview messages can name them. */
export const STATEMENT_IMPORT_COMMIT_FIELD_LABELS: Record<StatementImportCommitFormField, string> = {
  sourceKind: "Source kind",
  sourceInstitution: "Source institution",
  fundAccountId: "Fund account",
  externalAccountId: "External account",
  periodStart: "Period start",
  periodEnd: "Period end",
  retryReviewId: "Quarantine review ID",
  toleranceProfileId: "Tolerance profile"
};

/** Order the fields the way the Commit import form lays them out, so the list reads as a path. */
const STATEMENT_IMPORT_COMMIT_FIELD_ORDER: StatementImportCommitFormField[] = [
  "sourceKind",
  "sourceInstitution",
  "fundAccountId",
  "externalAccountId",
  "periodStart",
  "periodEnd",
  "toleranceProfileId"
];

export interface StatementImportPreviewRequirements {
  /** True when a file is selected but the commit form still holds the preview back. */
  blocked: boolean;
  missingFields: StatementImportCommitFormField[];
  missingLabels: string[];
  title: string;
  detail: string;
}

/**
 * Explains why a selected statement has not been previewed yet.
 *
 * The preview request carries the commit form's account and period, so the panel cannot parse a
 * file until those are supplied. That dependency used to be invisible: dropping a file with the
 * form still blank cleared the preview and its error and left no message at all, while the commit
 * button reported "Preview the statement before committing" -- a loop with no way out. This names
 * the fields the preview is waiting on so the user can act.
 */
export function buildStatementImportPreviewRequirements(
  form: StatementImportCommitFormState,
  file: StatementInput | null
): StatementImportPreviewRequirements {
  const errors = validateStatementImportCommitForm(form, file);
  const missingFields = STATEMENT_IMPORT_COMMIT_FIELD_ORDER.filter((field) => field in errors);
  const blocked = file !== null && missingFields.length > 0;
  const missingLabels = missingFields.map((field) => STATEMENT_IMPORT_COMMIT_FIELD_LABELS[field]);

  return {
    blocked,
    missingFields,
    missingLabels,
    title: blocked ? "Preview is waiting on the commit details" : "",
    detail: blocked
      ? `Meridian reads ${file?.name ?? "the statement"} against a fund account and reporting period, so it cannot preview until you complete ${formatFieldList(missingLabels)} under Commit import below.`
      : ""
  };
}

function formatFieldList(labels: string[]): string {
  if (labels.length === 0) {
    return "the commit details";
  }

  if (labels.length === 1) {
    return labels[0];
  }

  return `${labels.slice(0, -1).join(", ")} and ${labels[labels.length - 1]}`;
}

export interface StatementMappingProfileFieldDraft {
  canonicalField: string;
  sourceColumn: string;
  aliasesText: string;
  required: boolean;
}

export interface StatementMappingProfileActivityCodeDraft {
  sourceCode: string;
  canonicalActivityType: string;
}

export interface StatementMappingProfileDraft {
  schemaVersion: number;
  profileId: string;
  displayName: string;
  format: string;
  csvDelimiter: string;
  csvQuote: string;
  csvHasHeader: boolean;
  bank?: { version: number; encoding: string; signConvention: string } | null;
  culture: string;
  dateFormatsText: string;
  fields: StatementMappingProfileFieldDraft[];
  activityCodes: StatementMappingProfileActivityCodeDraft[];
  notes: string;
  lastAcceptedFingerprint: string | null;
  /** Read-only: the draft mirrors a built-in profile and can only be cloned, not saved. */
  isBuiltIn: boolean;
  /** True when the draft was cloned from another profile and needs a fresh profile id. */
  isClone: boolean;
}

export function buildStatementMappingProfileDraft(
  profile: StatementMappingProfile,
  options: { clone?: boolean } = {}
): StatementMappingProfileDraft {
  const clone = options.clone === true;
  return {
    schemaVersion: profile.schemaVersion,
    profileId: clone ? `${profile.profileId}-copy` : profile.profileId,
    displayName: clone ? `${profile.displayName} (copy)` : profile.displayName,
    format: profile.format,
    csvDelimiter: profile.csv?.delimiter ?? ",",
    csvQuote: profile.csv?.quote ?? "\"",
    csvHasHeader: profile.csv?.hasHeader ?? true,
    bank: profile.csv?.bank ? { ...profile.csv.bank, version: clone ? 1 : profile.csv.bank.version } : undefined,
    culture: profile.culture ?? "",
    dateFormatsText: (profile.dateFormats ?? []).join(", "),
    fields: profile.fields.map((field) => ({
      canonicalField: field.canonicalField,
      sourceColumn: field.sourceColumn,
      aliasesText: (field.aliases ?? []).join(", "),
      required: field.required
    })),
    activityCodes: profile.activityCodes.map((code) => ({
      sourceCode: code.sourceCode,
      canonicalActivityType: code.canonicalActivityType
    })),
    notes: profile.notes ?? "",
    lastAcceptedFingerprint: clone ? null : profile.lastAcceptedFingerprint,
    isBuiltIn: clone ? false : profile.isBuiltIn,
    isClone: clone
  };
}

export function statementMappingProfileFromDraft(draft: StatementMappingProfileDraft): StatementMappingProfile {
  return {
    schemaVersion: draft.schemaVersion,
    profileId: draft.profileId.trim(),
    displayName: draft.displayName.trim(),
    format: draft.format.trim() || "csv",
    csv: draft.format.trim().toLowerCase() === "ofx"
      ? null
      : {
          delimiter: draft.csvDelimiter || ",",
          quote: draft.csvQuote || "\"",
          hasHeader: draft.csvHasHeader,
          ...(draft.bank ? { bank: draft.bank } : {})
        },
    culture: draft.culture.trim() || null,
    dateFormats: splitDraftList(draft.dateFormatsText),
    fields: draft.fields
      .filter((field) => field.canonicalField.trim() || field.sourceColumn.trim())
      .map((field) => ({
        canonicalField: field.canonicalField.trim(),
        sourceColumn: field.sourceColumn.trim(),
        aliases: splitDraftList(field.aliasesText),
        required: field.required
      })),
    activityCodes: draft.activityCodes
      .filter((code) => code.sourceCode.trim() || code.canonicalActivityType.trim())
      .map((code) => ({
        sourceCode: code.sourceCode.trim(),
        canonicalActivityType: code.canonicalActivityType.trim()
      })),
    lastAcceptedFingerprint: draft.lastAcceptedFingerprint,
    isBuiltIn: false,
    notes: draft.notes.trim() || null
  };
}

function splitDraftList(text: string): string[] | null {
  const values = text
    .split(/[,\n]/)
    .map((value) => value.trim())
    .filter(Boolean);
  return values.length > 0 ? values : null;
}

export type StatementColumnConfidenceBadgeVariant = "success" | "paper" | "warning" | "danger";

export function statementColumnConfidenceBadgeVariant(
  confidence: StatementColumnConfidence | string
): StatementColumnConfidenceBadgeVariant {
  switch (confidence) {
    case "Exact":
      return "success";
    case "Alias":
      return "paper";
    case "Fuzzy":
      return "warning";
    default:
      return "danger";
  }
}

export type StatementIssueBadgeVariant = "danger" | "warning" | "outline";

export function statementIssueBadgeVariant(severity: string): StatementIssueBadgeVariant {
  switch (severity) {
    case "Error":
      return "danger";
    case "Warning":
      return "warning";
    default:
      return "outline";
  }
}

export type StatementImportCommitOutcome = "committed" | "duplicate";

export interface StatementImportPanelViewModel {
  loading: boolean;
  loadError: ApiErrorDisplay | null;
  connectors: StatementConnectorDescriptor[];
  accounts: StatementImportAccount[];
  accountsError: ApiErrorDisplay | null;
  retryReviewId: string | null;
  quarantineConfirmed: boolean;
  confirmQuarantine: (confirmed: boolean) => void;
  profiles: StatementMappingProfile[];
  selectedFile: StatementInput | null;
  selectedConnectorId: string;
  selectedProfileId: string;
  selectedConnector: StatementConnectorDescriptor | null;
  fileAccept: string;
  preview: StatementImportPreview | null;
  previewBusy: boolean;
  rowDispositions: Record<string, StatementImportRowDisposition>;
  setRowDisposition: (decision: StatementImportRowDisposition | null, rowId: string) => void;
  previewError: ApiErrorDisplay | null;
  issues: StatementImportIssue[];
  hasBlockingIssues: boolean;
  kindSummaries: StatementKindSummary[];
  selectedKind: string | null;
  selectedKindSummary: StatementKindSummary | null;
  selectKind: (kind: string) => void;
  /** Why a selected file has not been previewed yet; blocked is false once nothing is missing. */
  previewRequirements: StatementImportPreviewRequirements;
  selectFile: (file: StatementInput | null) => void;
  selectDelivery: (account: StatementImportAccount, id: string, name: string, recovery?: StatementRecovery | null) => void;
  selectConnector: (connectorId: string) => void;
  selectProfile: (profileId: string) => void;
  applyProfileSuggestion: (profileId: string) => void;
  profileDraft: StatementMappingProfileDraft | null;
  profileDraftError: string | null;
  profileSaveBusy: boolean;
  profileSaveError: ApiErrorDisplay | null;
  profileSaveMessage: string | null;
  editProfile: (profileId: string) => void;
  cloneProfile: (profileId: string) => void;
  closeProfileEditor: () => void;
  updateProfileDraft: (patch: Partial<StatementMappingProfileDraft>) => void;
  addProfileDraftField: () => void;
  removeProfileDraftField: (index: number) => void;
  updateProfileDraftField: (index: number, patch: Partial<StatementMappingProfileFieldDraft>) => void;
  addProfileDraftActivityCode: () => void;
  removeProfileDraftActivityCode: (index: number) => void;
  updateProfileDraftActivityCode: (index: number, patch: Partial<StatementMappingProfileActivityCodeDraft>) => void;
  saveProfileDraft: () => Promise<void>;
  commitForm: StatementImportCommitFormState;
  commitFormErrors: StatementImportCommitFormErrors;
  updateCommitForm: (field: StatementImportCommitFormField, value: string) => void;
  commitBusy: boolean;
  commitError: ApiErrorDisplay | null;
  commitResult: StatementImportCommitResult | null;
  commitOutcome: StatementImportCommitOutcome | null;
  commitDisabledReason: string | null;
  canCommit: boolean;
  commit: () => Promise<void>;
}

export interface UseStatementImportPanelOptions {
  services?: Partial<StatementImportPanelServices>;
}

export function useStatementImportPanelViewModel(
  options: UseStatementImportPanelOptions = {}
): StatementImportPanelViewModel {
  const optionsServices = options.services;
  const services: StatementImportPanelServices = useMemo(
    () => ({ ...DEFAULT_SERVICES, ...optionsServices }),
    [optionsServices]
  );

  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState<ApiErrorDisplay | null>(null);
  const [connectors, setConnectors] = useState<StatementConnectorDescriptor[]>([]);
  const [accounts, setAccounts] = useState<StatementImportAccount[]>([]);
  const [accountsError, setAccountsError] = useState<ApiErrorDisplay | null>(null);
  const [quarantineConfirmed, confirmQuarantine] = useState(false);
  const [profiles, setProfiles] = useState<StatementMappingProfile[]>([]);
  const [selectedFile, setSelectedFile] = useState<StatementInput | null>(null);
  const [selectedConnectorId, setSelectedConnectorId] = useState("");
  const [selectedProfileId, setSelectedProfileId] = useState("");
  const [preview, setPreview] = useState<StatementImportPreview | null>(null);
  const [previewEpoch, setPreviewEpoch] = useState(0);
  const commitBusyRef = useRef(false);
  const [rowDispositions, setRowDispositions] = useState<Record<string, StatementImportRowDisposition>>({});
  const [previewBinding, setPreviewBinding] = useState<{ file: StatementInput; connectorId: string; profileId: string; form: string } | null>(null);
  const setRowDisposition = useCallback((decision: StatementImportRowDisposition | null, rowId: string) => {
    if (commitBusyRef.current) return;
    setRowDispositions((current) => {
      const next = { ...current };
      if (decision) next[rowId] = decision; else delete next[rowId];
      return next;
    });
  }, []);
  const [previewBusy, setPreviewBusy] = useState(false);
  const [previewError, setPreviewError] = useState<ApiErrorDisplay | null>(null);
  const [selectedKind, setSelectedKind] = useState<string | null>(null);
  const [profileDraft, setProfileDraft] = useState<StatementMappingProfileDraft | null>(null);
  const [profileDraftError, setProfileDraftError] = useState<string | null>(null);
  const [profileSaveBusy, setProfileSaveBusy] = useState(false);
  const [profileSaveError, setProfileSaveError] = useState<ApiErrorDisplay | null>(null);
  const [profileSaveMessage, setProfileSaveMessage] = useState<string | null>(null);
  const [commitForm, setCommitForm] = useState<StatementImportCommitFormState>(DEFAULT_STATEMENT_IMPORT_COMMIT_FORM);
  const [commitFormErrors, setCommitFormErrors] = useState<StatementImportCommitFormErrors>({});
  const [commitBusy, setCommitBusy] = useState(false);
  const [commitError, setCommitError] = useState<ApiErrorDisplay | null>(null);
  const [commitResult, setCommitResult] = useState<StatementImportCommitResult | null>(null);

  const retryReviewId = commitResult?.status === "Quarantined"
    ? commitResult.reviewId ?? null
    : commitForm.retryReviewId?.trim() || null;
  const previewRevisionRef = useRef(0);
  const commitFormRef = useRef(commitForm);
  commitFormRef.current = commitForm;
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      previewRevisionRef.current += 1;
    };
  }, []);

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setLoadError(null);
    setAccountsError(null);
    setAccounts([]);
    void services.getAccounts().then((available) => {
      if (!cancelled) setAccounts(available);
    }).catch((error) => {
      if (!cancelled) setAccountsError(describeApiError(error, "Authorized fund accounts could not be loaded."));
    });
    Promise.all([services.getConnectors(), services.listMappingProfiles()])
      .then(([nextConnectors, nextProfiles]) => {
        if (cancelled) {
          return;
        }

        setConnectors(nextConnectors);
        setProfiles(nextProfiles);
      })
      .catch((error) => {
        if (cancelled) {
          return;
        }

        setLoadError(describeApiError(error, "Statement connector library failed to load."));
      })
      .finally(() => {
        if (!cancelled) {
          setLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [services]);

  const runPreview = useCallback(async (args: { file: StatementInput; connectorId: string; profileId: string }) => {
    if (Object.keys(validateStatementImportCommitForm(commitFormRef.current, args.file)).length > 0) {
      previewRevisionRef.current += 1;
      setPreview(null);
      setPreviewError(null);
      setPreviewBusy(false);
      setSelectedKind(null);
      return;
    }

    const revision = previewRevisionRef.current + 1;
    previewRevisionRef.current = revision;
    setPreviewBusy(true);
    confirmQuarantine(false);
    setPreviewError(null);
    setRowDispositions({});
    const binding = { ...args, form: JSON.stringify(commitFormRef.current) };

    try {
      const next = await services.previewImport({
        file: args.file,
        retryReviewId,
        connectorId: args.connectorId || undefined,
        mappingProfileId: args.profileId || undefined,
        externalAccountId: commitFormRef.current.externalAccountId.trim(),
        sourceKind: commitFormRef.current.sourceKind,
        sourceInstitution: commitFormRef.current.sourceInstitution.trim(),
        fundAccountId: commitFormRef.current.fundAccountId.trim(),
        periodStart: commitFormRef.current.periodStart.trim(),
        toleranceProfileId: commitFormRef.current.toleranceProfileId.trim() || undefined,
        periodEnd: commitFormRef.current.periodEnd.trim()
      });
      if (previewRevisionRef.current !== revision || !mountedRef.current) {
        return;
      }

      if ("deliveryId" in args.file && args.file.recovery) {
        const recovery = args.file.recovery;
        if (next.reviewId !== recovery.reviewId) throw new Error("The original statement review no longer matches the current accounting scope.");
        setRowDispositions(Object.fromEntries(recovery.rowDispositions.map(d => [d.rowId, d])));
      }
      setPreview(next);
      setPreviewBinding(binding);
      setSelectedKind((current) => {
        if (current && next.kindSummaries.some((summary) => summary.kind === current)) {
          return current;
        }

        return next.kindSummaries[0]?.kind ?? null;
      });
    } catch (error) {
      if (previewRevisionRef.current !== revision || !mountedRef.current) {
        return;
      }

      setPreview(null);
      setPreviewError(describeApiError(error, "Statement import preview failed."));
    } finally {
      if (previewRevisionRef.current === revision && mountedRef.current) {
        setPreviewBusy(false);
      }
    }
  }, [services, retryReviewId]);

  useEffect(() => {
    const pendingRevision = previewRevisionRef.current + 1;
    previewRevisionRef.current = pendingRevision;
    setPreview(null);
    setPreviewError(null);
    setPreviewBusy(false);
    setSelectedKind(null);

    if (!selectedFile || Object.keys(validateStatementImportCommitForm(commitForm, selectedFile)).length > 0) {
      return;
    }

    const previewFile = selectedFile;
    const timer = window.setTimeout(() => {
      if (previewRevisionRef.current !== pendingRevision) {
        return;
      }

      void runPreview({
        file: previewFile,
        connectorId: selectedConnectorId,
        profileId: selectedProfileId
      });
    }, STATEMENT_IMPORT_PREVIEW_DEBOUNCE_MS);

    return () => {
      window.clearTimeout(timer);
      if (previewRevisionRef.current === pendingRevision) {
        previewRevisionRef.current += 1;
      }
    };
  }, [commitForm, runPreview, selectedConnectorId, selectedFile, selectedProfileId, previewEpoch]);

  const selectFile = useCallback((file: StatementInput | null) => {
    if (commitBusyRef.current) return;
    setSelectedFile(file);
    setCommitResult(null);
    setCommitError(null);
  }, []);

  const selectDelivery = useCallback((account: StatementImportAccount, id: string, name: string, recovery?: StatementRecovery | null) => {
    if (commitBusyRef.current) return;
    setSelectedConnectorId("");
    setSelectedProfileId("");
    setProfileDraft(null);
    setCommitForm({ ...DEFAULT_STATEMENT_IMPORT_COMMIT_FORM, sourceKind: "custodian",
      sourceInstitution: account.institution, fundAccountId: account.accountId, externalAccountId: account.accountCode,
      periodStart: recovery?.periodStart ?? "", periodEnd: recovery?.periodEnd ?? "",
      toleranceProfileId: recovery?.toleranceProfileId ?? "" });
    setCommitFormErrors({});
    selectFile({ deliveryId: id, name, recovery });
  }, [selectFile]);

  const selectConnector = useCallback((connectorId: string) => {
    if (commitBusyRef.current) return;
    setSelectedConnectorId(connectorId);
    const connector = connectors.find((entry) => entry.connectorId === connectorId) ?? null;
    let nextProfileId = selectedProfileId;
    if (!nextProfileId && connector?.defaultProfileId) {
      nextProfileId = connector.defaultProfileId;
      setSelectedProfileId(nextProfileId);
    }

    // The connector is the institution, so fill that blocking field in rather than making the user
    // retype what they just picked. Only ever fills a blank: a value the user typed is theirs.
    // Fund account and period are deliberately not guessed -- a wrong one misfiles the statement.
    if (connector?.displayName) {
      setCommitForm((current) => (
        current.sourceInstitution.trim()
          ? current
          : { ...current, sourceInstitution: connector.displayName }
      ));
    }
  }, [connectors, selectedProfileId]);

  const selectProfile = useCallback((profileId: string) => {
    if (commitBusyRef.current) return;
    setSelectedProfileId(profileId);
  }, []);

  const applyProfileSuggestion = selectProfile;

  const editProfile = useCallback((profileId: string) => {
    const profile = profiles.find((entry) => entry.profileId === profileId);
    if (!profile) {
      return;
    }

    setProfileDraft(buildStatementMappingProfileDraft(profile));
    setProfileDraftError(null);
    setProfileSaveError(null);
    setProfileSaveMessage(null);
  }, [profiles]);

  const cloneProfile = useCallback((profileId: string) => {
    const profile = profiles.find((entry) => entry.profileId === profileId);
    if (!profile) {
      return;
    }

    setProfileDraft(buildStatementMappingProfileDraft(profile, { clone: true }));
    setProfileDraftError(null);
    setProfileSaveError(null);
    setProfileSaveMessage(null);
  }, [profiles]);

  const closeProfileEditor = useCallback(() => {
    setProfileDraft(null);
    setProfileDraftError(null);
    setProfileSaveError(null);
  }, []);

  const updateProfileDraft = useCallback((patch: Partial<StatementMappingProfileDraft>) => {
    setProfileDraft((current) => (current ? { ...current, ...patch } : current));
    setProfileDraftError(null);
    setProfileSaveMessage(null);
  }, []);

  const addProfileDraftField = useCallback(() => {
    setProfileDraft((current) => current
      ? {
          ...current,
          fields: [...current.fields, { canonicalField: "", sourceColumn: "", aliasesText: "", required: false }]
        }
      : current);
  }, []);

  const removeProfileDraftField = useCallback((index: number) => {
    setProfileDraft((current) => current
      ? { ...current, fields: current.fields.filter((_, i) => i !== index) }
      : current);
  }, []);

  const updateProfileDraftField = useCallback((index: number, patch: Partial<StatementMappingProfileFieldDraft>) => {
    setProfileDraft((current) => current
      ? {
          ...current,
          fields: current.fields.map((field, i) => (i === index ? { ...field, ...patch } : field))
        }
      : current);
  }, []);

  const addProfileDraftActivityCode = useCallback(() => {
    setProfileDraft((current) => current
      ? {
          ...current,
          activityCodes: [...current.activityCodes, { sourceCode: "", canonicalActivityType: "" }]
        }
      : current);
  }, []);

  const removeProfileDraftActivityCode = useCallback((index: number) => {
    setProfileDraft((current) => current
      ? { ...current, activityCodes: current.activityCodes.filter((_, i) => i !== index) }
      : current);
  }, []);

  const updateProfileDraftActivityCode = useCallback(
    (index: number, patch: Partial<StatementMappingProfileActivityCodeDraft>) => {
      setProfileDraft((current) => current
        ? {
            ...current,
            activityCodes: current.activityCodes.map((code, i) => (i === index ? { ...code, ...patch } : code))
          }
        : current);
    },
    []
  );

  const saveProfileDraft = useCallback(async () => {
    const draft = profileDraft;
    if (!draft || profileSaveBusy || commitBusyRef.current) {
      return;
    }

    if (draft.isBuiltIn) {
      setProfileDraftError("Built-in profiles are read-only. Clone the profile to edit a copy.");
      return;
    }

    if (!draft.profileId.trim()) {
      setProfileDraftError("Profile id is required.");
      return;
    }

    if (!draft.displayName.trim()) {
      setProfileDraftError("Display name is required.");
      return;
    }

    setProfileDraftError(null);
    setProfileSaveBusy(true);
    setProfileSaveError(null);
    setProfileSaveMessage(null);

    try {
      const saved = await services.upsertMappingProfile(statementMappingProfileFromDraft(draft));
      const nextProfiles = await services.listMappingProfiles();
      if (!mountedRef.current) {
        return;
      }

      setProfiles(nextProfiles);
      setProfileDraft(buildStatementMappingProfileDraft(saved));
      setProfileSaveMessage(`Saved mapping profile ${saved.displayName}.`);
      setSelectedProfileId(saved.profileId);
      setPreview(null);
      setPreviewBinding(null);
      setRowDispositions({});
      setPreviewEpoch((current) => current + 1);
    } catch (error) {
      if (!mountedRef.current) {
        return;
      }

      setProfileSaveError(describeApiError(error, "Saving the mapping profile failed."));
    } finally {
      if (mountedRef.current) {
        setProfileSaveBusy(false);
      }
    }
  }, [profileDraft, profileSaveBusy, services]);

  const updateCommitForm = useCallback((field: StatementImportCommitFormField, value: string) => {
    if (commitBusyRef.current) return;
    const account = field === "fundAccountId" ? accounts.find((option) => option.accountId === value) : null;
    setCommitForm((current) => ({
      ...current,
      [field]: value,
      ...(account ? { sourceInstitution: account.institution } : {})
    }));
    setCommitFormErrors((current) => {
      if (!(field in current)) {
        return current;
      }

      const next = { ...current };
      delete next[field];
      return next;
    });
    setCommitResult(null);
    setCommitError(null);
  }, [accounts]);

  const issues = preview?.issues ?? [];
  const hasBlockingIssues = issues.some((issue) => issue.severity === "Error");
  const kindSummaries = useMemo(() => preview?.kindSummaries ?? [], [preview]);
  const selectedKindSummary = useMemo(
    () => kindSummaries.find((summary) => summary.kind === selectedKind) ?? null,
    [kindSummaries, selectedKind]
  );

  const previewRequirements = useMemo(
    () => buildStatementImportPreviewRequirements(commitForm, selectedFile),
    [commitForm, selectedFile]
  );

  const commitDisabledReason = useMemo(() => {
    if (!selectedFile) {
      return "Select a statement file before committing the import.";
    }

    // Report the field that actually holds things up rather than asking for a preview the panel
    // is itself refusing to run.
    if (previewRequirements.blocked) {
      return `Complete ${previewRequirements.missingLabels.join(", ")} below so Meridian can preview the statement.`;
    }

    if (commitBusy) {
      return "Statement import is already being committed.";
    }

    if (profileSaveBusy) {
      return "Wait for the mapping profile to finish saving, then review the refreshed preview.";
    }

    if (previewBusy) {
      return "Wait for the statement preview to finish before committing.";
    }

    if (previewError) {
      return "Resolve the statement preview failure before committing.";
    }

    if (!preview) {
      return "Preview the statement before committing.";
    }

    if (!preview.reviewId) {
      return "This server did not retain a reviewed preview. Refresh the preview before committing.";
    }
    if (!previewBinding || previewBinding.file !== selectedFile || previewBinding.connectorId !== selectedConnectorId
      || previewBinding.profileId !== selectedProfileId || previewBinding.form !== JSON.stringify(commitForm)) {
      return "The import details changed. Wait for a fresh preview before committing.";
    }
    if (Object.values(rowDispositions).some((decision) => !decision.reason.trim())) {
      return "Enter a reason for each row decision before committing.";
    }

    if (preview.quarantineToken && preview.quarantinedRows?.length && !retryReviewId) {
      return quarantineConfirmed ? null : "Confirm quarantine of the failed rows before committing valid rows.";
    }
    if (hasBlockingIssues || preview.status !== "ReadyToImport") {
      return "Resolve preview errors before committing the statement import.";
    }

    return null;
  }, [commitBusy, quarantineConfirmed, retryReviewId, hasBlockingIssues, preview, previewBusy, previewError, previewRequirements, selectedFile, previewBinding, selectedConnectorId, selectedProfileId, commitForm, rowDispositions, profileSaveBusy]);

  const commit = useCallback(async () => {
    if (commitBusyRef.current) {
      return;
    }

    const errors = validateStatementImportCommitForm(commitForm, selectedFile);
    setCommitFormErrors(errors);
    if (Object.keys(errors).length > 0) {
      setCommitError({
        summary: "Fix the highlighted fields before committing the statement import.",
        details: Object.values(errors)
      });
      return;
    }

    if (commitDisabledReason) {
      setCommitError({
        summary: commitDisabledReason,
        details: []
      });
      return;
    }

    commitBusyRef.current = true;
    setCommitBusy(true);
    setCommitError(null);
    if (!retryReviewId) setCommitResult(null);

    try {
      const result = await services.commitImport({
        file: selectedFile!,
        connectorId: selectedConnectorId || undefined,
        mappingProfileId: selectedProfileId || undefined,
        externalAccountId: commitForm.externalAccountId.trim(),
        sourceKind: commitForm.sourceKind,
        sourceInstitution: commitForm.sourceInstitution.trim(),
        fundAccountId: commitForm.fundAccountId.trim(),
        periodStart: commitForm.periodStart.trim(),
        periodEnd: commitForm.periodEnd.trim(),
        toleranceProfileId: commitForm.toleranceProfileId.trim() || undefined,
        reviewId: preview!.reviewId,
        quarantineToken: quarantineConfirmed ? preview!.quarantineToken : undefined,
        retryReviewId,
        rowDispositions: Object.values(rowDispositions)
      });
      if (!mountedRef.current) {
        return;
      }

      setCommitResult(result);
      if (result.status === "Quarantined") return;
      if (commitForm.retryReviewId) {
        setCommitForm((current) => ({ ...current, retryReviewId: "" }));
      }
      // A duplicate commit still means this statement's data is in the workspace, so both
      // outcomes satisfy the "import sample or real data" activation step.
      void recordActivationOutcome(ACTIVATION_OUTCOME_KEYS.dataImported);
    } catch (error) {
      if (!mountedRef.current) {
        return;
      }

      setCommitError(describeApiError(error, "Statement import commit failed."));
    } finally {
      commitBusyRef.current = false;
      if (mountedRef.current) {
        setCommitBusy(false);
      }
    }
  }, [commitDisabledReason, quarantineConfirmed, retryReviewId, commitForm, selectedConnectorId, selectedFile, selectedProfileId, services, preview, rowDispositions]);

  const selectedConnector = useMemo(
    () => connectors.find((entry) => entry.connectorId === selectedConnectorId) ?? null,
    [connectors, selectedConnectorId]
  );

  const fileAccept = useMemo(() => {
    const extensions = selectedConnector
      ? selectedConnector.fileExtensions
      : connectors.flatMap((connector) => connector.fileExtensions);
    const normalized = Array.from(new Set(
      extensions
        .map((extension) => extension.trim())
        .filter(Boolean)
        .map((extension) => (extension.startsWith(".") ? extension : `.${extension}`))
    ));
    return normalized.length > 0 ? normalized.join(",") : "*";
  }, [connectors, selectedConnector]);

  const commitOutcome: StatementImportCommitOutcome | null = commitResult
    ? (commitResult.duplicate ? "duplicate" : "committed")
    : null;

  return {
    loading,
    loadError,
    connectors,
    accounts,
    accountsError,
    quarantineConfirmed,
    confirmQuarantine,
    retryReviewId,
    profiles,
    selectedFile,
    selectedConnectorId,
    selectedProfileId,
    selectedConnector,
    fileAccept,
    preview,
    previewBusy,
    rowDispositions,
    setRowDisposition,
    previewError,
    issues,
    hasBlockingIssues,
    kindSummaries,
    selectedKind,
    selectedKindSummary,
    selectKind: setSelectedKind,
    previewRequirements,
    selectFile,
    selectDelivery,
    selectConnector,
    selectProfile,
    applyProfileSuggestion,
    profileDraft,
    profileDraftError,
    profileSaveBusy,
    profileSaveError,
    profileSaveMessage,
    editProfile,
    cloneProfile,
    closeProfileEditor,
    updateProfileDraft,
    addProfileDraftField,
    removeProfileDraftField,
    updateProfileDraftField,
    addProfileDraftActivityCode,
    removeProfileDraftActivityCode,
    updateProfileDraftActivityCode,
    saveProfileDraft,
    commitForm,
    commitFormErrors,
    updateCommitForm,
    commitBusy,
    commitError,
    commitResult,
    commitOutcome,
    commitDisabledReason,
    canCommit: commitDisabledReason === null,
    commit
  };
}
