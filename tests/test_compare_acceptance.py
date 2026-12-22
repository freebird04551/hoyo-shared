import json
import tempfile
import unittest
from pathlib import Path

from scripts.compare_acceptance import compare, compare_inventory


class AcceptanceTests(unittest.TestCase):
    def test_only_directory_size_can_vary(self):
        row = [4096, 1797534519863274900, 16, 562949953525040, 1]
        before = {"cn": {"blocks/01": row}}
        after = {"cn": {"blocks/01": [0, *row[1:]]}}
        self.assertEqual(compare_inventory(before, after), 1)
        self.assertEqual(compare_inventory(after, before), 1)
        self.assertEqual(before["cn"]["blocks/01"][0], 4096)
        for i, value in ((0, -1), (1, row[1] + 1), (2, 17), (2, 32), (3, row[3] + 1), (4, 2)):
            changed = [0, *row[1:]]
            changed[i] = value
            with self.subTest(field=i, value=value), self.assertRaises(ValueError):
                compare_inventory(before, {"cn": {"blocks/01": changed}})

    def test_files_and_paths_remain_strict(self):
        row = [4096, 100, 32, 9007199254740992, 1]
        before = {"cn": {"a": row}}
        for i in range(5):
            changed = row.copy()
            changed[i] += 1
            with self.subTest(field=i), self.assertRaises(ValueError):
                compare_inventory(before, {"cn": {"a": changed}})
        for entries in ({}, {"A": row}, {"a": row, "b": row}, {"a": row[:-1]}):
            self.assertRaises(ValueError, compare_inventory, before, {"cn": entries})
        link = {"cn": {"a": [0, 100, 0x410, 12, 1]}}
        self.assertRaises(ValueError, compare_inventory, link, link)

    def test_digests_still_checked_after_ignored_size(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            for stage, size in (("before", 4096), ("after", 0)):
                inventory = {"cn": {"dir": [size, 1, 16, 1, 1]}, "real": {"file": [1, 1, 32, 2, 1]}}
                (root / f"{stage}-inventory.json").write_text(json.dumps(inventory))
            targets = ("after-keys", "final-runtime-cn", "launcher-final")
            original = json.dumps({"cn": "a" * 64})
            for name in ("before-keys", "runtime-cn", "launcher-before", *targets):
                (root / f"{name}.json").write_text(original)
            self.assertIn("1 directory size differences ignored", compare(root))
            for name in targets:
                path = root / f"{name}.json"
                path.write_text(json.dumps({"cn": "b" * 64}))
                with self.subTest(name=name), self.assertRaises(ValueError):
                    compare(root)
                path.write_text(original)
            (root / "launcher-final.json").write_text('{"cn":1,"cn":2}')
            self.assertRaisesRegex(ValueError, "Duplicate", compare, root)
