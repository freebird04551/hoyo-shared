"""Read-only comparison of the paired JSON records from a real-game acceptance run."""

import argparse
import json
import re
import stat
from pathlib import Path


def compare_inventory(before, after):
    """Compare [size, mtime_ns, Windows attributes, file ID, link count]."""
    ignored = 0
    if not before or before.keys() != after.keys():
        raise ValueError("Inventory groups missing or changed")
    for group, old in before.items():
        new = after[group]
        if not isinstance(old, dict) or not isinstance(new, dict) or not old:
            raise ValueError(f"Invalid or empty inventory: {group}")
        for name in old.keys() | new.keys():
            a, b = old.get(name), new.get(name)
            for row in (a, b):
                if (not isinstance(row, list) or len(row) != 5 or any(type(v) is not int for v in row)
                        or row[0] < 0 or row[3] <= 0 or row[4] <= 0):
                    raise ValueError(f"Missing or invalid entry: {group}/{name}")
                if row[2] & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                    raise ValueError(f"Reparse point: {group}/{name}")
            if a != b:
                if a[1:] != b[1:] or not (a[2] & stat.FILE_ATTRIBUTE_DIRECTORY):
                    raise ValueError(f"Metadata changed: {group}/{name} {a} -> {b}")
                ignored += 1
    return ignored


def compare(directory):
    def unique(pairs):
        data = dict(pairs)
        if len(data) != len(pairs):
            raise ValueError("Duplicate JSON key")
        return data

    def read(name):
        data = json.loads((directory / name).read_bytes(), object_pairs_hook=unique)
        if not isinstance(data, dict) or not data:
            raise ValueError(f"Missing records: {name}")
        return data

    before = read("before-inventory.json")
    ignored = compare_inventory(before, read("after-inventory.json"))
    clients = before.keys() - {"real"}
    if not clients or "real" not in before:
        raise ValueError("Missing client or workspace inventory")
    checked = 0
    for group in before:
        if group == "real":
            first, last = "before-keys.json", "after-keys.json"
        elif re.fullmatch(r"[a-z0-9_-]+", group):
            first, last = f"runtime-{group}.json", f"final-runtime-{group}.json"
        else:
            raise ValueError(f"Invalid client: {group}")
        a, b = read(first), read(last)
        for path in a.keys() | b.keys():
            digest = a.get(path)
            if not isinstance(digest, str) or digest != b.get(path) or not re.fullmatch(r"[0-9a-fA-F]{64}", digest):
                raise ValueError(f"Missing or changed SHA256: {first} / {path}")
        checked += len(a)
    launcher = read("launcher-before.json")
    if launcher.keys() != clients or launcher != read("launcher-final.json"):
        raise ValueError("Launcher records changed")
    return (f"PASS {sum(map(len, before.values()))} entries, {checked} SHA256 checks, "
            f"launcher records unchanged, {ignored} directory size differences ignored")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    try:
        print(compare(parser.parse_args().directory))
    except (OSError, ValueError) as error:
        parser.exit(1, f"FAIL {error}\n")
