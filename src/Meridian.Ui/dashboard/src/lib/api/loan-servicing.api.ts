/**
 * Loan servicing commands and the records they leave behind.
 *
 * Every command carries a caller-supplied command id. Resending the same request with the same id
 * returns the recorded outcome instead of applying it twice, so callers keep the id until the
 * command succeeds or its inputs change. No development fixture stands in for these routes.
 */
import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { postJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  BookDrawdownRequest,
  CreateLoanRequest,
  LoanCashTransaction,
  LoanContractDetail,
  LoanDailyAccrual,
  LoanJournal,
  LoanPaymentAllocation,
  LoanPaymentPreview,
  LoanPaymentRequest,
  LoanProjectionRun,
  LoanReconciliationException,
  LoanReconciliationResult,
  LoanReconciliationRun,
  LoanServicingState
} from "@/types/loan-servicing.types";

const live = (options: ApiRequestOptions) => ({ ...options, allowDevelopmentFallback: false });
const forLoan = (route: string, loanId: string) => route.replace("{loanId:guid}", encodeURIComponent(loanId));

function command<T>(route: string, request: unknown, commandId: string): Promise<T> {
  return postJson<T>(route, { command: request, metadata: { commandId, sourceSystem: "meridian.workstation", replayFlag: false } }, live({}));
}

export const createLoan = (request: CreateLoanRequest, commandId: string) =>
  command<LoanContractDetail>(UI_API_ROUTES.DirectLendingLoans, request, commandId);

export const getLoan = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanContractDetail>(forLoan(UI_API_ROUTES.DirectLendingLoanById, loanId), live(options));

export const activateLoan = (loanId: string, activationDate: string, commandId: string) =>
  command<LoanContractDetail>(forLoan(UI_API_ROUTES.DirectLendingActivate, loanId), { activationDate }, commandId);

export const bookLoanDrawdown = (loanId: string, request: BookDrawdownRequest, commandId: string) =>
  command<LoanServicingState>(forLoan(UI_API_ROUTES.DirectLendingDrawdowns, loanId), request, commandId);

export const postLoanAccrual = (loanId: string, accrualDate: string, commandId: string) =>
  command<LoanDailyAccrual>(forLoan(UI_API_ROUTES.DirectLendingDailyAccruals, loanId), { accrualDate }, commandId);

/** Calculates the allocation through the payment command's own decision. Records nothing. */
export const previewLoanPayment = (loanId: string, request: LoanPaymentRequest) =>
  postJson<LoanPaymentPreview>(forLoan(UI_API_ROUTES.DirectLendingPaymentPreview, loanId), request, live({}));

export const recordLoanPayment = (loanId: string, request: LoanPaymentRequest, commandId: string) =>
  command<LoanServicingState>(forLoan(UI_API_ROUTES.DirectLendingPayments, loanId), request, commandId);

export const getLoanServicingState = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanServicingState>(forLoan(UI_API_ROUTES.DirectLendingServicingState, loanId), live(options));

export const getLoanCashTransactions = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanCashTransaction[]>(forLoan(UI_API_ROUTES.DirectLendingCashTransactions, loanId), live(options));

export const getLoanPaymentAllocations = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanPaymentAllocation[]>(forLoan(UI_API_ROUTES.DirectLendingPaymentAllocations, loanId), live(options));

export const getLoanJournals = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanJournal[]>(forLoan(UI_API_ROUTES.DirectLendingJournals, loanId), live(options));

export const postLoanJournal = (journalEntryId: string) =>
  postJson<LoanJournal>(UI_API_ROUTES.DirectLendingJournalPost.replace("{journalEntryId:guid}", encodeURIComponent(journalEntryId)), undefined, live({}));

export const getLoanProjections = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanProjectionRun[]>(forLoan(UI_API_ROUTES.DirectLendingProjections, loanId), live(options));

/** A null body lets the host choose the as-of date. */
export const updateLoanProjection = (loanId: string, commandId: string) =>
  postJson<LoanProjectionRun>(forLoan(UI_API_ROUTES.DirectLendingProjections, loanId), null, { ...live({}), commandId });

export const reconcileLoan = (loanId: string, request: { amountTolerance: number; dateToleranceDays: number }, commandId: string) =>
  postJson<LoanReconciliationRun>(forLoan(UI_API_ROUTES.DirectLendingReconcile, loanId), request, { ...live({}), commandId });

export const getLoanReconciliationRuns = (loanId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanReconciliationRun[]>(forLoan(UI_API_ROUTES.DirectLendingReconciliationRuns, loanId), live(options));

export const getLoanReconciliationResults = (runId: string, options: ApiRequestOptions = {}) =>
  apiGetJson<LoanReconciliationResult[]>(UI_API_ROUTES.DirectLendingReconciliationResults.replace("{runId:guid}", encodeURIComponent(runId)), live(options));

export const getLoanReconciliationExceptions = (options: ApiRequestOptions = {}) =>
  apiGetJson<LoanReconciliationException[]>(UI_API_ROUTES.DirectLendingReconciliationExceptions, live(options));

/** The server records the signed-in operator as the resolver, so none is sent. */
export const resolveLoanReconciliationException = (exceptionId: string, resolutionNote: string) =>
  postJson<LoanReconciliationException>(
    UI_API_ROUTES.DirectLendingReconciliationExceptionResolve.replace("{exceptionId:guid}", encodeURIComponent(exceptionId)),
    { resolutionNote, assignedTo: "" }, live({}));
