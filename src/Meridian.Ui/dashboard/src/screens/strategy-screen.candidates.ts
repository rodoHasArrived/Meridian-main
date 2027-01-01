import { useEffect, useState } from "react";
import type { StrategyRunReviewPacket } from "@/types";
import { getRunReviewPacket } from "@/lib/api";
import { RUN_COMPARE_MAX } from "./strategy-screen.comparison.view-model";

export function restoreCandidates(key?: string) {
  try {
    const saved = JSON.parse(key && sessionStorage.getItem(key) || "{}");
    const ids: string[] = Array.isArray(saved.ids)
      ? [...new Set<string>(saved.ids.filter((id: unknown) => typeof id === "string" && id.trim()))].slice(0, RUN_COMPARE_MAX) : [];
    return {
      ids,
      baseline: ids.includes(saved.baseline) ? saved.baseline as string : ids[0],
      focus: ids.includes(saved.focus) ? saved.focus as string : ids[0]
    };
  } catch {
    return { ids: [], baseline: undefined, focus: undefined };
  }
}

// Analytical evidence is read independently of the governed promotion evaluation.
export function useCandidatePackets(ids: string[], fund?: string) {
  const [packets, setPackets] = useState<Map<string, StrategyRunReviewPacket | null>>(new Map());
  useEffect(() => {
    let current = true;
    setPackets(new Map());
    for (const id of ids) {
      const read = fund ? getRunReviewPacket(id, fund) : getRunReviewPacket(id);
      void read.then(packet => {
        if (packet.runId !== id || packet.run.summary.runId !== id ||
            (fund && packet.run.summary.fundAccountId?.toLowerCase() !== fund.toLowerCase())) return null;
        return packet;
      }).catch(() => null).then(packet => {
        if (current) setPackets(previous => new Map(previous).set(id, packet));
      });
    }
    return () => { current = false; };
  }, [ids, fund]);
  return packets;
}

export function strategyVersion(packet?: StrategyRunReviewPacket | null) {
  const parameters = packet?.run.parameters;
  return ["strategyVersion", "strategy.version", "documentVersion", "designVersion", "version", "commit", "commitSha"]
    .map(key => parameters?.[key]?.trim()).find(Boolean);
}
