import hashlib
import importlib.util
import tempfile
import unittest
from pathlib import Path


spec = importlib.util.spec_from_file_location(
    "companion_manifest", Path(__file__).resolve().parents[1] / "build-companion-manifest.py"
)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class CompanionManifestTests(unittest.TestCase):
    def test_build_identity_binds_ordered_paths_sizes_and_bytes(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "changeproof.exe").write_bytes(b"synthetic executable")
            (root / "z.dll").write_bytes(b"original")
            (root / "a.json").write_bytes(b"{}")
            first = module.build_manifest(root)
            self.assertEqual(["a.json", "changeproof.exe", "z.dll"],
                             [entry["path"] for entry in first["files"]])
            canonical = "".join(
                f"{entry['path']}\0{entry['length']}\0{entry['sha256']}\n"
                for entry in first["files"]
            )
            self.assertEqual(hashlib.sha256(canonical.encode()).hexdigest(), first["buildId"])
            (root / "ChangeProof.Companion.json").write_text("excluded self-reference")
            self.assertEqual(first, module.build_manifest(root))
            (root / "z.dll").write_bytes(b"modified")
            self.assertNotEqual(first["buildId"], module.build_manifest(root)["buildId"])
            (root / "z.dll").write_bytes(b"original")
            (root / "z.dll").rename(root / "renamed.dll")
            self.assertNotEqual(first["buildId"], module.build_manifest(root)["buildId"])

    def test_rejects_non_companion_directory(self):
        with tempfile.TemporaryDirectory() as temporary:
            with self.assertRaises(ValueError):
                module.build_manifest(Path(temporary))


if __name__ == "__main__":
    unittest.main()
