import type { ExecutionOrderTerms, ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import type { OrderSubmitRequest } from "@/types";

export const ticketAccount = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";

export function paperOrderTerms(overrides: Partial<ExecutionOrderTerms> = {}): ExecutionOrderTerms {
  return {
    gatewayId: "paper", mode: "Paper", brokerName: "Paper simulator", basis: "GatewayDeclaration",
    orderTypes: ["Market", "Limit", "StopMarket", "StopLimit"], timeInForce: ["Day"],
    termsEnforcedAtAdmission: ["OrderType"], supportsExtendedHours: false,
    supportsOrderModification: false, supportsFractionalShares: true, supportsShortSelling: true,
    assetClasses: ["equity"], markets: ["US"], ...overrides
  };
}

type Impact = NonNullable<ServerOrderPreview["impact"]>;

// The service echoes request identity. Each scenario supplies its own expected position and money
// independently, so no quantity, price, or notional is inferred from the display rows.
export function ticketPreview(
  request: OrderSubmitRequest,
  impact: Partial<Impact> = {},
  overrides: Partial<ServerOrderPreview> = {}
): ServerOrderPreview {
  const now = Date.now();
  return {
    fingerprint: "paper-preview", evaluatedAt: new Date(now).toISOString(), expiresAt: new Date(now + 30_000).toISOString(),
    canSubmit: true, requiresApproval: false,
    checks: [{ code: "TEST", status: "passed", message: "Simulated account checks passed." }],
    impact: {
      fundAccountId: request.fundAccountId ?? ticketAccount,
      symbol: request.symbol, securityId: "instrument-1", executionMode: "Paper",
      side: request.side, orderType: request.type, quantity: String(request.quantity),
      unit: "shares", currency: "USD", contractMultiplier: "1", revision: "review-v1",
      ...impact
    },
    ...overrides
  };
}

export async function checkedTicket(request: OrderSubmitRequest, signal?: AbortSignal): Promise<ServerOrderPreview> {
  signal?.throwIfAborted();
  return ticketPreview(request);
}
