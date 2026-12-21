"""Verify the exact public JSON, including both deliberately invalid samples."""

from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "runtime/python"))
from common import jcs, read, sha
import task_compare

EXAMPLES = ROOT / "examples/offline"


class OfflineExamples(unittest.TestCase):
    def test_installed_anchors_and_outcomes(self):
        catalog = read(EXAMPLES / "catalog.json")
        self.assertTrue(catalog["synthetic"])
        expected = {
            "pass": "pass",
            "fail": "fail",
            "missing": "insufficient_evidence",
            "conflict": "insufficient_evidence",
        }
        self.assertEqual(len(catalog["records"]), len(expected))
        for item in catalog["records"]:
            key = item["id"]
            with self.subTest(example=key):
                folder = EXAMPLES / "evidence" / key
                self.assertEqual(item["lock"], sha(folder / "lock.json"))
                self.assertEqual(item["seal"], sha(folder / "seal.json"))
                snap = "snapshot." + item["version"] + ".json"
                self.assertEqual(
                    jcs(read(EXAMPLES / "orders" / snap)), read(folder / "lock.json")["sources"][snap]
                )
                result = task_compare.compare(folder, item["lock"], item["seal"])
                self.assertEqual(result["verdict"], expected.pop(key))
                self.assertEqual(result["verdict"], item["expected"])
                self.assertEqual(result["python"], result["csharp"])
                if result["verdict"] in ("pass", "fail"):
                    (case,) = result["python"]["cases"]
                    self.assertEqual(case["id"], catalog["task"])
                    self.assertTrue(case["submitted"] and case["reviewPassed"])
                    self.assertEqual(case["assertions"], [key == "pass"] * 2)
                    self.assertEqual(case["rawChecks"][0]["keys"], [catalog["task"]] * 2)
        self.assertFalse(expected)


if __name__ == "__main__":
    unittest.main()
