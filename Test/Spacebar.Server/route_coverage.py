"""Compare native route registrations with the pinned upstream OpenAPI (not behavioral coverage)."""

import argparse
from collections import Counter
import json
from pathlib import Path
import re
import subprocess
import sys


PROJECT = Path(__file__).resolve().parents[2] / "Server" / "Spacebar.Server"
HTTP_METHODS = {"GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD"}


def canonical(path):
    # Parameter names and ASP.NET binding constraints are not path segments on the wire.
    return re.sub(r"\{[^{}]+\}", "{}", path.rstrip("/") or "/")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, help="Published Spacebar.Server.dll; otherwise use the project's existing Debug build")
    parser.add_argument("--strict", action="store_true", help="Fail if any documented upstream method/path has no native registration")
    parser.add_argument("--mounted", nargs="?", const=Path(__file__).with_name("fixtures") / "upstream-routes.json", type=Path,
                        help="Compare to mounted TS routes; default to the checked-in live capture, or pass a new --routes-only inventory")
    args = parser.parse_args()
    spec = json.loads((PROJECT / "API/Resources/Assets/openapi.json").read_bytes())
    expected = {(method.upper(), canonical(path)): path for path, item in spec["paths"].items()
                for method in item if method.upper() in HTTP_METHODS}
    source = "documented upstream"
    if args.mounted:
        live = json.loads(args.mounted.read_bytes())
        if live["revision"] != "fb69198aa297df1a01f4a6a50ff2d10e62523b85":
            raise ValueError("Wrong upstream revision for mounted reference")
        expected = {}
        for entry in live["routes"]:
            method, path = entry.split(" ", 1)
            if method in HTTP_METHODS:
                shape = re.sub(r":([A-Za-z0-9_]+)", r"{\1}", path)
                expected[method, canonical(shape)] = path
        source = "mounted upstream"
    command = (["dotnet", str(args.dll)] if args.dll else
               ["dotnet", "run", "--project", str(PROJECT), "--no-build", "--no-launch-profile", "--"])
    listing = subprocess.run([*command, "--list-routes"], check=True, text=True, capture_output=True)
    native = set()
    signatures = Counter()
    for line in listing.stdout.splitlines():
        method, separator, path = line.partition(" ")
        if separator and method in HTTP_METHODS and path.startswith("/"):
            native.add((method, canonical(path)))
            signatures[method, re.sub(r"\{[a-zA-Z_][\w]*", "{param", path.rstrip("/") or "/")] += 1
    if not native:
        raise RuntimeError("The native host returned no route registrations")
    missing = sorted(expected.keys() - native)
    print(f"{len(expected) - len(missing)}/{len(expected)} {source} method/path pairs have a native registration.")
    duplicates = [(method, path) for (method, path), count in signatures.items() if count > 1]
    for method, path in duplicates:
        print(f"duplicate {method:6} {path}")
    for method, path in missing:
        print(f"missing  {method:6} {expected[method, path]}")
    return int(bool(duplicates) or (args.strict and bool(missing)))


if __name__ == "__main__":
    sys.exit(main())
