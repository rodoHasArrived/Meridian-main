import type { OrderSubmitRequest } from "@/types";
export { usesLimitPrice, usesStopPrice, ticketTypes, isWholeOrderQuantity } from "@/lib/order-request";

export type TicketType = OrderSubmitRequest["type"];
export const typeLabels: Record<TicketType, string> = {
  Market: "Market", Limit: "Limit", StopMarket: "Stop market", StopLimit: "Stop limit"
};

export function normalizeOrderSymbol(symbol: string) {
  return symbol.trim().toUpperCase();
}
