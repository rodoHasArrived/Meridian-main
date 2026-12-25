// A question for the broker or bank about one difference, as plain text and CSV. It is built from an
// explicit list of source facts, never from the case record, so internal notes, names, identifiers and
// reasons cannot reach it. Only references the other party issued are included.
import { maskAccountRef } from "@/lib/position-source";
import { safeTableCsv, type ExactDecimalCsvCell } from "@/lib/table-workbench";
import type { ReconciliationBreakQueueItem } from "@/types";
import type { BrokerStatementCashLeg, BrokerStatementCashRow } from "@/types/broker-statement-cash.types";
import type { StatementMatchAllocation } from "@/types/workstation-5";

type InquirySource = "Your statement" | "Your account activity" | "Our records";

export interface InquiryEntry {
  source: InquirySource;
  date: string | null;
  settlementDate: string | null;
  type: string | null;
  instrument: string | null;
  /** Undefined when the comparison is not about a holding. Null when it is and this side gave no quantity. */
  quantity?: string | null;
  amount: string | null;
  currency: string | null;
  /** The other party's own reference. Never set for our records. */
  reference: string | null;
}

export interface InquiryPack {
  /** Masked, or null when it is too short to mask. */
  account: string | null;
  entries: InquiryEntry[];
  differences: { label: string; amount: string; unit: string }[];
  question: string;
}

const NOT_GIVEN = "not given";
/** The host's unit for a quantity difference. Every other unit is a currency. */
const QUANTITY_UNIT = "units";

function maskedAccount(account: string | null | undefined): string | null {
  // The shared mask shows a short identifier whole, which would disclose it here.
  return (account?.trim().length ?? 0) > 4 ? maskAccountRef(account) : null;
}

const isNonZero = (value: string | null | undefined) => /[1-9]/.test(value ?? "");

function allocationEntry(row: StatementMatchAllocation, theirs: boolean, withQuantity: boolean): InquiryEntry {
  // An amount converted for our comparison is not what their statement shows.
  const conversion = row.fxConversion;
  return {
    source: theirs ? "Your statement" : "Our records",
    date: row.recordDate,
    settlementDate: row.settlementDate,
    type: row.transactionType ?? null,
    instrument: row.instrument,
    ...(withQuantity ? { quantity: row.quantity } : {}),
    amount: conversion ? conversion.sourceAmount : row.amount,
    currency: conversion ? conversion.fromCurrency : row.currency,
    reference: theirs ? row.externalTransactionId ?? null : null
  };
}

/** Null when the case holds no statement comparison to ask about. */
export function inquiryFromCase(item: ReconciliationBreakQueueItem): InquiryPack | null {
  const match = item.statementEvidence?.match;
  if (!match || (!match.sourceAllocations.length && !match.ledgerAllocations.length)) return null;
  const all = [...match.sourceAllocations, ...match.ledgerAllocations];
  // Cash records carry a zero quantity, which says nothing to the other party.
  const withQuantity = all.some(row => isNonZero(row.quantity));
  const theirs = match.sourceAllocations.map(row => allocationEntry(row, true, withQuantity));
  const ours = match.ledgerAllocations.map(row => allocationEntry(row, false, withQuantity));
  // A conversion changes amounts, not units, so only a difference in a currency is withheld.
  const converted = all.some(row => row.fxConversion);
  const residuals = theirs.length && ours.length
    ? match.residuals.filter(({ unit, residual }) => unit === QUANTITY_UNIT ? isNonZero(residual) : !converted) : [];
  return {
    account: maskedAccount(item.externalAccountId),
    entries: [...theirs, ...ours],
    differences: residuals.map(({ measure, residual, unit }) =>
      ({ label: `${measure}: your statement minus our records`, amount: residual, unit })),
    question: !ours.length
      ? "Our records have no entry that matches yours. Please confirm what this entry is for and send the supporting detail."
      : !theirs.length
        ? "We cannot find this entry on your statement. Please confirm whether you received it, and if so when and under which reference you booked it."
        : "Our records and your statement differ. Please confirm the correct details, and send any correction or supporting record."
  };
}

function legEntry(leg: BrokerStatementCashLeg, source: InquirySource): InquiryEntry {
  return {
    source, date: leg.date, settlementDate: leg.settlementDate ?? null, type: leg.activityType || null, instrument: leg.symbol ?? null,
    amount: leg.amount, currency: leg.currency || null, reference: leg.transactionId ?? null
  };
}

/** Asks only what the review supports: one entry alone does not mean the other source lacks it. */
function brokerCashQuestion({ classification, statement, broker }: BrokerStatementCashRow): string {
  switch (classification) {
    case "StatementOnly":
      return "This entry is on your statement, but we did not receive it in your account activity. Please confirm it and send the supporting detail.";
    case "BrokerOnly":
      return "This entry is in your account activity, but not on your statement. Please confirm it, and say which statement it belongs to.";
    case "Ambiguous":
      return "More than one entry shares this reference or these details, so we cannot tell which one applies. Please confirm which entries are valid, and whether any of them corrects or reverses another.";
    case "OutsidePeriod":
      return "This entry is dated outside the period of the statement, so we did not compare it. Please confirm its date and which statement it belongs to.";
    case "CurrencyMismatch":
      return "Your statement and your account activity show this entry in different currencies. Please confirm the correct currency and amount.";
    case "IdentityConflict":
      return "Your statement and your account activity use this reference for entries of a different type or instrument. Please confirm what the reference is for.";
    case "UnverifiedAmount":
      return "An amount of zero is shown for this entry. Please confirm the actual amount.";
    case "UnverifiedFee":
      return "The amounts agree, but your statement shows a separate fee for this entry. Please confirm the fee, and whether the amount already includes it.";
    case "UnverifiedType":
      return "The amounts agree, but your statement does not say what kind of transaction this is. Please confirm its type.";
    case "TimingDifference":
      return "The amounts agree, but the dates differ. Please confirm the trade, settlement and posting dates.";
    case "AmountDifference":
    case "FeeDiscrepancy":
      return "Your statement and your account activity show different amounts for this entry. Please confirm which is correct, and send any correction.";
    default:
      return statement && broker
        ? "We could not compare these two entries. Please confirm the type, currency, amount and date of each."
        : "We could not compare this entry with your other records. Please confirm its type, currency, amount, date and reference.";
  }
}

export function inquiryFromBrokerCash(row: BrokerStatementCashRow, account?: string | null): InquiryPack {
  const { statement, broker, brokerMinusStatement } = row;
  const comparable = statement && broker && statement.currency && statement.currency === broker.currency && isNonZero(brokerMinusStatement);
  return {
    account: maskedAccount(account),
    entries: [...(statement ? [legEntry(statement, "Your statement")] : []), ...(broker ? [legEntry(broker, "Your account activity")] : [])],
    differences: comparable && brokerMinusStatement ? [{ label: "Your account activity minus your statement", amount: brokerMinusStatement, unit: statement.currency }] : [],
    question: brokerCashQuestion(row)
  };
}

function entryLines(entry: InquiryEntry, number: number): string[] {
  return [
    `${number}. ${entry.source}`,
    `   Date: ${entry.date ?? NOT_GIVEN}`,
    ...(entry.settlementDate ? [`   Settlement date: ${entry.settlementDate}`] : []),
    ...(entry.type ? [`   Type: ${entry.type}`] : []),
    ...(entry.instrument ? [`   Instrument: ${entry.instrument}`] : []),
    ...(entry.quantity === undefined ? [] : [`   Quantity: ${entry.quantity ?? NOT_GIVEN}`]),
    `   Amount: ${entry.amount ?? NOT_GIVEN}${entry.amount && entry.currency ? ` ${entry.currency}` : ""}${entry.amount && !entry.currency ? " (currency not given)" : ""}`,
    ...(entry.source === "Our records" ? [] : [`   Your reference: ${entry.reference ?? NOT_GIVEN}`])
  ];
}

/** Source text goes on its own line, so a line break inside a value cannot pass for another field. */
export function inquiryText(pack: InquiryPack): string {
  const flat = (line: string) => line.replace(/[\r\n\t]+/g, " ");
  return [
    "Question about a statement entry",
    "",
    `Account: ${pack.account ?? "add your account reference"}`,
    "",
    "What we see",
    ...pack.entries.flatMap((entry, index) => entryLines(entry, index + 1)),
    "",
    ...(pack.differences.length ? ["Difference", ...pack.differences.map(({ label, amount, unit }) => `${label}: ${amount} ${unit}`), ""] : []),
    "Our question",
    pack.question
  ].map(flat).join("\n");
}

/** A decimal stays a number; anything else is text, which the shared writer protects from formulas. */
function amountCell(value: string | null): ExactDecimalCsvCell | string | null {
  return value !== null && /^-?\d+(?:\.\d+)?$/.test(value) ? { kind: "decimal", value } : value;
}

export function inquiryCsv(pack: InquiryPack): string {
  return safeTableCsv(
    ["Item", "Date", "Settlement date", "Type", "Instrument", "Quantity", "Amount", "Currency or unit", "Your reference"],
    [
      ...pack.entries.map(entry => [entry.source, entry.date, entry.settlementDate, entry.type, entry.instrument,
        amountCell(entry.quantity ?? null), amountCell(entry.amount), entry.currency, entry.reference]),
      ...pack.differences.map(({ label, amount, unit }) => unit === QUANTITY_UNIT
        ? [label, null, null, null, null, amountCell(amount), null, unit, null]
        : [label, null, null, null, null, null, amountCell(amount), unit, null]),
      [`Question: ${pack.question}`, null, null, null, null, null, null, null, null]
    ]);
}
