/** The label a step keeps when its preparer also approved it. The server decides when it applies. */
export const SELF_ATTESTED_LABEL = "Self-attested, not independently reviewed";

/** A person's name, followed by the label when they approved their own work. */
export function withAttestation(actor: string, step: { selfAttested?: boolean | null } | null | undefined): string {
  return step?.selfAttested ? `${actor} · ${SELF_ATTESTED_LABEL}` : actor;
}
