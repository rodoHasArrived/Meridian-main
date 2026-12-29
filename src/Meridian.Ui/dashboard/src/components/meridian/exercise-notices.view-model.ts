import { parseExactDecimal } from "@/lib/exact-decimal";
import type { CashFlowExerciseEligibility, ContractualExerciseEntry } from "@/types/contractual-cash-flow.types";
import type { ExerciseNotice, ExerciseNoticeWatch, ExerciseNoticeWindow } from "@/types/exercise-notices.types";

export type NoticeTermsCheck =
  | { status: "unchecked" }
  | { status: "matches"; entry: CashFlowExerciseEligibility }
  | { status: "differs"; reason: string };

export const entryKey = (entry: Pick<CashFlowExerciseEligibility, "side" | "streamId" | "entryStartDate">) => `${entry.side}:${entry.streamId}:${entry.entryStartDate}`;

export function sameDecimal(left: string | number, right: string | number): boolean {
  const a = parseExactDecimal(left);
  const b = parseExactDecimal(right);
  if (!a || !b) return false;
  const scale = Math.max(a.scale, b.scale);
  const units = (value: typeof a) => value.units * 10n ** BigInt(scale - value.scale) * (value.negative ? -1n : 1n);
  return units(a) === units(b);
}

/**
 * Compares a notice with the call and put entries of the last preview. This is guidance for the operator:
 * the server repeats the check, and its answer decides, when a scenario uses the notice.
 */
export function checkNoticeAgainstTerms(
  notice: Pick<ExerciseNotice, "side" | "streamId" | "exerciseDate" | "noticeDate" | "price">,
  eligibility: CashFlowExerciseEligibility[],
  entries: ContractualExerciseEntry[],
  windows: ExerciseNoticeWindow[] = []
): NoticeTermsCheck {
  if (eligibility.length === 0) return { status: "unchecked" };
  const entry = eligibility.find((item) => item.side === notice.side && item.streamId === notice.streamId
    && notice.exerciseDate >= item.entryStartDate && notice.exerciseDate <= item.windowEnd
    && (item.dates.length === 0 || item.dates.includes(notice.exerciseDate)));
  if (!entry) return { status: "differs", reason: `The retained terms have no ${notice.side.toLowerCase()} on ${notice.exerciseDate}.` };
  const terms = entries.find((item) => entryKey({ ...item, entryStartDate: item.startDate }) === entryKey(entry));
  if (terms?.makeWhole) return { status: "differs", reason: "The terms price this exercise with a make-whole formula, which a noticed fixed price cannot support." };
  if (terms?.cleanPrice == null) return { status: "differs", reason: "The terms state no fixed price for this exercise, so the noticed price cannot be checked." };
  if (!sameDecimal(terms.cleanPrice, notice.price)) return { status: "differs", reason: `The notice states ${notice.price}; the retained terms state ${terms.cleanPrice}.` };
  if (terms.partialRedemption === "ByLot") return { status: "differs", reason: "This exercise redeems selected lots, which a scenario on this page cannot choose." };
  const { earliest, latest } = noticeBounds(notice, terms, windows);
  if (earliest && notice.noticeDate < earliest) return { status: "differs", reason: `The notice is dated ${notice.noticeDate}; the terms allow notice from ${earliest}.` };
  if (latest && notice.noticeDate > latest) return { status: "differs", reason: `The notice is dated ${notice.noticeDate}; the terms required it by ${latest}.` };
  return { status: "matches", entry };
}

/** Calendar-day bounds follow from the terms; business-day bounds need the server's calendar, so they come from its windows. */
function noticeBounds(notice: Pick<ExerciseNotice, "side" | "exerciseDate">, terms: ContractualExerciseEntry, windows: ExerciseNoticeWindow[]) {
  const window = windows.find((item) => item.kind === notice.side && item.exerciseDate === notice.exerciseDate);
  if (window || terms.noticeDayType !== "Calendar") return { earliest: window?.earliestNoticeDate ?? null, latest: window?.latestNoticeDate ?? null };
  const back = (days: number | null | undefined) => days == null ? null : new Date(Date.parse(`${notice.exerciseDate}T00:00:00Z`) - days * 86_400_000).toISOString().slice(0, 10);
  return { earliest: back(terms.maximumNoticeDays), latest: back(terms.minimumNoticeDays) };
}

/** True when a security has no exercise rights to give notice of, so the section would only be noise. */
export function hasNoExerciseRights(watch: ExerciseNoticeWatch | null, notices: ExerciseNotice[], eligibility: CashFlowExerciseEligibility[]): boolean {
  return notices.length === 0 && eligibility.length === 0 && watch?.blockers.some((blocker) => blocker.code === "UnsupportedAssetClass") === true;
}

/**
 * The first whole second at or after a server instant, as the cutoff field writes it. A scenario may use a
 * notice only when its cutoff is not earlier than the approval, so the fraction is rounded up, never down.
 */
export function cutoffCovering(instant: string): string {
  return new Date(Math.ceil(Date.parse(instant) / 1000 + (/\.\d{3}\d*[1-9]/.test(instant) ? 0.001 : 0)) * 1000).toISOString().slice(0, 19);
}

/** SHA-256 of a file, computed in the browser. The file is not uploaded. */
export async function fileSha256(file: Blob): Promise<string> {
  if (!globalThis.crypto?.subtle) throw new Error("This page cannot read files securely. Enter the SHA-256 value instead.");
  const digest = await crypto.subtle.digest("SHA-256", await file.arrayBuffer());
  return Array.from(new Uint8Array(digest)).map((value) => value.toString(16).padStart(2, "0")).join("");
}
