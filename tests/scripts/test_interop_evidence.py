"""Reconstruct and verify both original synthetic time-in-force run manifests."""

from hashlib import sha256
import json
from pathlib import Path
import unittest


EVIDENCE = Path(__file__).resolve().parents[2] / "docs/testing/evidence/external-engine-interop-2026-12-13"
# SHA-256 of the complete, unmodified CLI outputs (including the derived experiment identity).
MANIFEST_SHA256 = {
    "meridian.native-backtest": "b3ff1fb07327459f6708b434e4be759baa1214b4e82f44192ad86666c21635bd",
    "nautechsystems.nautilus-trader": "76d19c1712bdefc43489b02fc2b0738c75e6c5d2e417dce550c14feb92f9f3c1",
}


def reconstruct_manifest(component_id: str) -> bytes:
    """Use the same five inputs and LF separators as EngineRunManifest.ReproducibilityKey."""
    text = (EVIDENCE / f"manifest.{component_id}.inputs.json").read_text(encoding="utf-8")
    data = json.loads(text)
    engine = data["engine"]
    identity = "\n".join([
        data["scenario"]["contentHash"],
        engine["componentId"],
        engine["version"] or "-",
        engine["adapterVersion"] or "-",
        data["assumptionsHash"],
    ])
    digest = sha256(identity.encode("utf-8")).hexdigest()
    # Preserve the CLI's escaping, ordering and decimal formatting byte for byte.
    return text.replace('  "status":', f'  "reproducibilityKey": "{digest}",\n  "status":', 1).encode("utf-8")


class InteropEvidenceTests(unittest.TestCase):
    def test_time_in_force_manifests_match_original_cli_outputs(self):
        for component_id, expected in MANIFEST_SHA256.items():
            with self.subTest(component_id=component_id):
                raw = reconstruct_manifest(component_id)
                self.assertEqual(sha256(raw).hexdigest(), expected)
                manifest = json.loads(raw)
                self.assertTrue(manifest["scenario"]["synthetic"])
                self.assertEqual(manifest["engine"]["componentId"], component_id)
                self.assertEqual(manifest["status"], "Completed")


if __name__ == "__main__":
    unittest.main()
