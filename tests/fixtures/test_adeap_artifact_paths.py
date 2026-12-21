"""Focused checks for ADEAP workspace paths and artifact-set digests."""

from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

from verify_adeap_documents import artifact_files, artifact_set_digest, digest, scope_within, task_receipts


class ArtifactPathsTests(unittest.TestCase):
    def test_unordered_multi_artifact_receipt_uses_utf8_path_order(self):
        a = {"path": "Assets/A.json", "digest": "sha256:" + "1" * 64}
        bmp = {"path": "Assets/\ue000.json", "digest": "sha256:" + "2" * 64}
        supplementary = {"path": "Assets/\U00010000.json", "digest": "sha256:" + "3" * 64}
        expected = digest([a, bmp, supplementary])
        artifacts = [supplementary, bmp, a]
        self.assertNotEqual(expected, digest(artifacts))
        self.assertEqual(expected, artifact_set_digest(artifacts))
        receipt = {"taskId": "task", "checkId": "check", "artifactSetDigest": expected}
        package = SimpleNamespace(ref=lambda *_: (Path("check.json"), receipt))
        result = {"taskId": "task", "artifacts": artifacts, "checks": [{}]}
        self.assertEqual({"check": (Path("check.json"), receipt)}, task_receipts(package, Path("result.json"), result))

    def test_noncanonical_or_unsafe_file_paths_are_rejected(self):
        for path in ("", "/Assets/a", "../a", "Assets/../a", "Assets/./a", "Assets//a",
                     "Assets/", "Assets\\a", "C:/Assets/a", "Assets/a\x7f", "Assets/cafe\u0301.json"):
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "^invalid_artifact_path$"):
                artifact_set_digest([{"path": path, "digest": ""}])
        self.assertTrue(scope_within("Assets/café.json", "Assets/"))
        self.assertFalse(scope_within("assets/café.json", "Assets/"))
        with self.assertRaisesRegex(ValueError, "^invalid_write_scope$"):
            scope_within("Assets/a", "Assets//")

    def test_duplicate_path_is_invalid_even_with_different_content(self):
        with self.assertRaisesRegex(ValueError, "^duplicate_artifact_path$"):
            artifact_set_digest([
                {"path": "Assets/a", "digest": "sha256:" + "1" * 64},
                {"path": "Assets/a", "digest": "sha256:" + "2" * 64},
            ])

    def test_file_lookup_treats_percent_characters_literally(self):
        with TemporaryDirectory() as directory:
            workspace = Path(directory)
            literal = workspace / "file%2Fname.txt"
            literal.write_bytes(b"literal")
            artifact = {"path": literal.name, "digest": ""}
            self.assertEqual([(artifact, literal.resolve(), literal.name)],
                             list(artifact_files(workspace / "result.json", [artifact])))

    def test_distinct_labels_of_the_same_host_file_collide(self):
        with TemporaryDirectory() as directory:
            workspace = Path(directory)
            original = workspace / "one"
            original.write_bytes(b"one")
            (workspace / "two").hardlink_to(original)
            artifacts = [{"path": "one"}, {"path": "two"}]
            with self.assertRaisesRegex(ValueError, "^artifact_path_collision$"):
                list(artifact_files(workspace / "result.json", artifacts))


if __name__ == "__main__":
    unittest.main()
