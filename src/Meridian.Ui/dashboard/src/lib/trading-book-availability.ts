import type { TradingOperatorReadiness, TradingPosition, TradingWorkspaceResponse } from "@/types";
import { isUnavailableLabel } from "./format";

export interface TradingPositionSource {
  positions?: TradingPosition[] | null;
  positionsAvailable?: boolean | null;
}

/** A legacy nonempty book carries its rows as evidence. An empty one needs an explicit verdict. */
export function readTradingPositions(source: TradingPositionSource | null | undefined): TradingPosition[] | null {
  if (!source || !Array.isArray(source.positions)) return null;
  if (source.positionsAvailable !== true && (source.positionsAvailable !== undefined || !source.positions.length)) return null;
  // Older hosts could send a row of em dashes headed "No open positions". Reject the whole
  // population on invalid identity rather than counting it or treating an omitted row as flat.
  return source.positions.every((row) =>
    typeof row?.symbol === "string" && !isUnavailableLabel(row.symbol)
    && (row.positionKey == null || (typeof row.positionKey === "string" && !isUnavailableLabel(row.positionKey)))
    && (row.side === "Long" || row.side === "Short")
    && typeof row.quantity === "string" && !isUnavailableLabel(row.quantity)
  ) ? source.positions : null;
}

/** The order manager supplies both open orders and recent fills. */
export function hasTradingOrders(source: TradingWorkspaceResponse | null | undefined): boolean {
  return !!source && Array.isArray(source.openOrders) && Array.isArray(source.fills)
    && (source.ordersAvailable === true || (source.ordersAvailable === undefined && (source.openOrders.length > 0 || source.fills.length > 0)))
    && source.openOrders.every(row => typeof row?.orderId === "string" && !isUnavailableLabel(row.orderId))
    && source.fills.every(row => typeof row?.fillId === "string" && !isUnavailableLabel(row.fillId));
}

/** Every explicit account on a projection or work item must agree with the selection. */
export function matchesReadinessScope(readiness: TradingOperatorReadiness | null | undefined, account?: string | null): boolean {
  if (!account || !readiness) return true;
  return [
    readiness.brokerageRecovery?.fundAccountId,
    readiness.brokerageSync?.fundAccountId,
    ...(readiness.workItems ?? []).map(item => item.fundAccountId)
  ].every(id => id == null || (typeof id === "string" && id.toLowerCase() === account.toLowerCase()));
}
