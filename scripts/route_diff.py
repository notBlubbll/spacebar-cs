"""Diff an upstream Express route tree against the native Spacebar route table or a Discord oracle.

The native server exposes its registered routes with `--list-routes`:

    dotnet Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll --list-routes

Every upstream in this project (discord-oss, spacebarchat/server, meowcord) is an
Express app whose routes are file-based: a file under `src/api/routes` mounts at the
directory path, `index.ts` mounts at its own directory, and `router.get("/x", ...)`
adds `/x` below that. This script reconstructs those method+path pairs from a checkout
(or straight from git, for sparse/empty working trees) and diffs them against native.

It also supports an **oracle** mode: compare a candidate repo against a known
Discord-compatible tree (discord-oss `e9d908f3`) and, with `--discord-only`, fail when
the candidate has a route path the oracle lacks and the built-in exclusion allowlist
does not name. That allowlist is the meowcord federation/cross-instance surface, which
is deliberately not a Discord feature.

Examples (from the repository root):

    python scripts/route_diff.py "D:\\...\\oss-e9d908f3"
    python scripts/route_diff.py ../spacebar-server --git-ref fb69198a --show both
    python scripts/route_diff.py ../meowcord --git-ref origin/main --group
    python scripts/route_diff.py ../discord-oss --native-routes routes.txt --show extra
    python scripts/route_diff.py ../discord-oss --native-routes routes.txt --known-covered "POST /api/auth/mfa/{}"
    python scripts/route_diff.py ../meowcord --git-ref main --oracle "D:\\...\\oss-e9d908f3" --discord-only

Stdlib only. Paths are canonicalised before comparison: parameter names and ASP.NET
binding constraints collapse to `{}`, a version segment (`/api/v9`) collapses to
`/api`, and trailing slashes are ignored.
"""

import argparse
from collections import Counter
import json
from pathlib import Path
import re
import subprocess
import sys
from urllib.parse import unquote


HTTP_METHODS = ("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD")
NATIVE_METHODS = set(HTTP_METHODS) | {"CONNECT", "TRACE"}
# (relative route root, URL prefix). First match wins; roots are tried in this order.
ROOT_CANDIDATES = (
    ("src/api/routes", "/api/v9"),
    ("apps/api/src/api/routes", "/api/v9"),
    ("apps/server/src/api/routes", "/api/v9"),
    ("src/api/routes_toplevel", ""),
    ("src/routes", "/api/v9"),
)
SOURCE_SUFFIXES = (".ts", ".js", ".mts", ".cts", ".mjs", ".cjs")

# Route paths (Discord-style, without /api) that exist only because meowcord adds
# federation / cross-instance features. None of these is a Discord feature, so they are
# excluded from harvesting no matter how complete the meowcord implementation is.
MEOWCORD_EXCLUSIONS = (
    "/admin/federation",
    "/admin/federation/announce",
    "/admin/federation/blocks",
    "/admin/federation/blocks/{block_id}",
    "/admin/federation/delivery",
    "/admin/federation/guilds",
    "/admin/federation/guilds/{guild_id}",
    "/admin/federation/moves",
    "/admin/federation/moves/{move_id}",
    "/admin/federation/refresh",
    "/admin/federation/registry",
    "/admin/federation/settings",
    "/admin/federation/shadows",
    "/admin/federation/usage",
    "/admin/federation/verified",
    "/federation/discovery",
    "/federation/discovery/guilds/{guild_id}",
    "/federation/invites/{instance}/{code}",
    "/federation/moves",
    "/federation/objects",
    "/federation/users/lookup",
    "/guilds/{guild_id}/global-discovery",
    "/users/{user_id}/remote-badges",
)
# The same diff run over `src/api/routes_toplevel` (not part of the 526-file API count) finds
# root-mounted federation and fork-metadata families. They are the same non-Discord surface,
# so they are excluded by prefix rather than by exact path.
MEOWCORD_TOPLEVEL_EXCLUSIONS = ("/federation/v2", "/.well-known/meowcord")

# router.<method>( ... ); the first argument is parsed separately so arrays and
# computed paths are handled correctly.
ROUTE_HEAD = re.compile(
    r"""\brouter\s*\.\s*(get|post|put|patch|delete|options|head|all)\s*\(""",
    re.IGNORECASE,
)
# router.route("/x").get(...).patch(...)
ROUTE_CHAIN = re.compile(
    r"""\brouter\s*\.\s*route\s*\(\s*["'`]([^"'`]*)["'`]\s*\)((?:\s*\.\s*(?:get|post|put|patch|delete|options|head|all)\s*\([^)]*\))+)""",
    re.IGNORECASE,
)
CHAIN_METHOD = re.compile(r"""\.\s*(get|post|put|patch|delete|options|head|all)\s*\(""", re.IGNORECASE)


def canonical(path):
    """Compare paths by shape, not by parameter name, binding constraint or API version."""
    path = unquote(path)
    # Express 5 optional wildcard: /docs{/*splat} also matches /docs.
    path = re.sub(r"\{/\*[^}]+\}", "", path)
    path = re.sub(r"\{\*[^}]+\}", "{}", path)
    path = re.sub(r"\{[^{}]+\}", "{}", path)
    path = re.sub(r"(?<=/):[^/]+", "{}", path)
    path = re.sub(r"^/api/v\d+(?=/|$)", "/api", path)
    path = re.sub(r"/+", "/", path)
    return path.rstrip("/") or "/"


def discord_path(path):
    """Strip the /api mount so paths read like the Discord docs (/guilds/{guild_id})."""
    path = canonical(path)
    return path[4:] if path == "/api" or path.startswith("/api/") else path


def normalise_segment(segment):
    """#channel_id (Express), [id] (Next-style) and :id all become {id}."""
    segment = unquote(segment)
    if segment.startswith("#") and len(segment) > 1:
        return "{" + segment[1:] + "}"
    if segment.startswith("[") and segment.endswith("]") and len(segment) > 2:
        return "{" + segment[1:-1] + "}"
    if segment.startswith(":") and len(segment) > 1:
        return "{" + segment[1:] + "}"
    return segment


def file_url_path(relative, prefix):
    """Map a route file (relative to its route root) to its mount URL."""
    parts = list(Path(relative).with_suffix("").parts)
    if parts and parts[-1] == "index":
        parts.pop()
    url = "/".join(normalise_segment(part) for part in parts)
    prefix = prefix.rstrip("/")
    if url:
        return (prefix + "/" + url) if prefix else "/" + url
    return prefix or "/"


def _quoted(text, index):
    """Read a quoted string starting at index; return (value, end) or (None, index)."""
    quote = text[index]
    if quote not in ('"', "'", chr(96)):
        return None, index
    out = []
    position = index + 1
    while position < len(text):
        character = text[position]
        if character == "\\":
            out.append(text[position:position + 2])
            position += 2
            continue
        if character == quote:
            return "".join(out), position + 1
        out.append(character)
        position += 1
    return None, index


def _first_argument_paths(text, index):
    """Literal paths in a router call's first argument: a string or an array of strings."""
    position = index
    while position < len(text) and text[position].isspace():
        position += 1
    if position >= len(text):
        return []
    if text[position] in ('"', "'", chr(96)):
        value, _end = _quoted(text, position)
        return [value] if value is not None else []
    if text[position] == "[":
        paths = []
        position += 1
        while position < len(text):
            if text[position] in ('"', "'", chr(96)):
                value, end = _quoted(text, position)
                if value is not None:
                    paths.append(value)
                position = end if end > position else position + 1
            elif text[position] == "]":
                break
            else:
                position += 1
        return paths
    return []


def extract_methods(text):
    """Yield (method, subpath) for every Express route call with a literal path.

    Computed paths (router.get(path, ...)) and template literals with `${` interpolation
    are skipped: they cannot be resolved statically and used to produce bare mount-point
    false positives.
    """
    for match in ROUTE_CHAIN.finditer(text):
        base = match.group(1)
        if "${" in base:
            continue
        for method in CHAIN_METHOD.finditer(match.group(2)):
            yield method.group(1).upper(), base
    for match in ROUTE_HEAD.finditer(text):
        method = match.group(1).upper()
        for path in _first_argument_paths(text, match.end()):
            if "${" in path:
                continue
            yield method, path or "/"


def join_path(base, sub):
    if not sub or sub == "/":
        return base or "/"
    return (base.rstrip("/") or "") + "/" + sub.lstrip("/")


def is_route_source(name):
    name = name.replace("\\", "/")
    if not name.endswith(SOURCE_SUFFIXES):
        return False
    if name.endswith((".d.ts", ".test.ts", ".spec.ts", ".test.js", ".spec.js")):
        return False
    lowered = "/" + name.lower() + "/"
    return not any(part in lowered for part in ("/tests/", "/__tests__/", "/test/", "/fixtures/"))


def discover_roots(names):
    """Pick route roots from a list of repo-relative file names."""
    roots = []
    for root, prefix in ROOT_CANDIDATES:
        prefix_slash = root.rstrip("/") + "/"
        if any(name.startswith(prefix_slash) for name in names):
            roots.append((root, prefix))
    if roots:
        return roots
    # Unknown layout: accept any directory whose last two components are api/routes.
    seen = set()
    for name in names:
        parts = name.split("/")
        for index in range(len(parts) - 2):
            if parts[index] == "api" and parts[index + 1] == "routes":
                candidate = "/".join(parts[:index + 2])
                if candidate not in seen:
                    seen.add(candidate)
                    roots.append((candidate, "/api/v9"))
    return roots


def parse_root_arguments(values, names):
    if not values:
        return discover_roots(names)
    roots = []
    for value in values:
        if "=" in value and not value.startswith("="):
            prefix, root = value.split("=", 1)
        else:
            root = value
            # routes_toplevel mounts at /, everything else is the versioned API surface.
            prefix = "" if root.replace("\\", "/").rstrip("/").endswith("routes_toplevel") else "/api/v9"
        roots.append((root.replace("\\", "/").strip("/"), prefix))
    return roots


def read_filesystem(repo, roots):
    files = []
    for root, prefix in roots:
        directory = repo / root
        if not directory.is_dir():
            print(f"warning: route root not found: {directory}", file=sys.stderr)
            continue
        for path in sorted(directory.rglob("*")):
            if path.is_file() and is_route_source(path.name):
                files.append((path.relative_to(repo).as_posix(), prefix, path.read_text(encoding="utf-8", errors="replace")))
    return files


def git(repo, *args):
    return subprocess.run(["git", "-C", str(repo), *args], check=True, text=True, capture_output=True)


def read_git(repo, ref, roots):
    """Read every route file through one `git cat-file --batch` (sparse checkouts, empty worktrees).

    `git archive` is not usable here: meowcord has tracked names with ':' that Windows
    refuses to unpack, even into a tar stream.
    """
    listing = git(repo, "ls-tree", "-r", "--name-only", ref).stdout.splitlines()
    wanted = []
    for root, prefix in roots:
        root_slash = root.rstrip("/") + "/"
        wanted.extend((name, prefix) for name in listing
                      if name.startswith(root_slash) and is_route_source(name))
    if not wanted:
        return []
    request = "".join(f"{ref}:{name}\n" for name, _prefix in wanted).encode()
    result = subprocess.run(["git", "-C", str(repo), "cat-file", "--batch"], input=request,
                            check=True, capture_output=True)
    data = result.stdout
    files = []
    position = 0
    for name, prefix in wanted:
        newline = data.index(b"\n", position)
        header = data[position:newline].split()
        if len(header) != 3:
            raise RuntimeError(f"git cat-file could not read {ref}:{name}")
        size = int(header[2])
        start = newline + 1
        files.append((name, prefix, data[start:start + size].decode("utf-8", errors="replace")))
        position = start + size + 1
    return files


def _relative_to_root(name, roots):
    for root, _prefix in roots:
        root_slash = root.rstrip("/") + "/"
        if name.startswith(root_slash):
            return name[len(root_slash):]
    return name


def collect_upstream(repo, ref, root_arguments):
    if ref:
        names = git(repo, "ls-tree", "-r", "--name-only", ref).stdout.splitlines()
        roots = parse_root_arguments(root_arguments, names)
        files = read_git(repo, ref, roots)
    else:
        names = [path.relative_to(repo).as_posix() for path in repo.rglob("*") if path.is_file()]
        roots = parse_root_arguments(root_arguments, names)
        files = read_filesystem(repo, roots)
    routes = {}
    for name, prefix, text in files:
        base = file_url_path(_relative_to_root(name, roots), prefix)
        for method, sub in extract_methods(text):
            methods = HTTP_METHODS if method == "ALL" else (method,)
            for item in methods:
                routes.setdefault((item, canonical(join_path(base, sub))), name)
    return routes, files, roots


def parse_route_lines(lines, methods=NATIVE_METHODS):
    routes = {}
    pattern = re.compile(r"^([A-Z]+)\s+(/\S*)$")
    for line in lines:
        line = line.strip()
        match = pattern.match(line)
        if match and match.group(1) in methods:
            routes.setdefault((match.group(1), canonical(match.group(2))), line)
    return routes


def load_route_inventory(path, methods=NATIVE_METHODS):
    raw = Path(path).read_text(encoding="utf-8")
    if not raw.lstrip().startswith(("{", "[")):
        return parse_route_lines(raw.splitlines(), methods)
    data = json.loads(raw)
    entries = data.get("routes", []) if isinstance(data, dict) else data
    lines = []
    for entry in entries:
        if isinstance(entry, str):
            lines.append(entry)
        elif isinstance(entry, dict):
            lines.append(f"{entry.get('method', 'GET')} {entry.get('path', '/')}")
    return parse_route_lines(lines, methods)


def collect_any(path, ref, root_arguments):
    path = Path(path).resolve()
    if path.is_file():
        return load_route_inventory(path, set(HTTP_METHODS)), [], []
    return collect_upstream(path, ref, root_arguments)


def load_native(args, repo_root):
    if args.native_routes:
        return load_route_inventory(args.native_routes), f"file {args.native_routes}"
    commands = [
        ["dotnet", "run", "--project", str(repo_root / "Spacebar.API"), "--no-build", "--no-launch-profile", "--", "--list-routes"],
        ["dotnet", str(repo_root / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll"), "--list-routes"],
    ]
    last = None
    for command in commands:
        try:
            result = subprocess.run(command, cwd=repo_root, text=True, capture_output=True)
        except FileNotFoundError as error:
            last = error
            continue
        if result.returncode == 0 or result.stdout.strip():
            return parse_route_lines(result.stdout.splitlines()), "native --list-routes"
        last = RuntimeError(result.stderr.strip() or result.stdout.strip())
    raise RuntimeError(f"Could not list native routes: {last}")


def area_of(path):
    parts = [part for part in path.split("/") if part]
    if parts and parts[0] == "api":
        parts = parts[1:]
    return parts[0] if parts else "/"


def split_allowlist(paths, allowed, prefixes=()):
    allowed_set = set(allowed)
    prefix_set = tuple(prefixes)

    def is_allowed(path):
        return path in allowed_set or any(path == prefix or path.startswith(prefix + "/") for prefix in prefix_set)

    permitted = sorted(path for path in paths if is_allowed(path))
    denied = sorted(path for path in paths if not is_allowed(path))
    return permitted, denied


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("upstream", type=Path, help="Candidate checkout (or a route inventory file)")
    parser.add_argument("--git-ref", help="Read route files from this git ref instead of the working tree (sparse checkouts, pinned SHAs)")
    parser.add_argument("--routes-root", action="append", default=[], metavar="[PREFIX=]PATH",
                        help="Route root inside the repo; repeatable. Default: auto-detect (src/api/routes on /api/v9, routes_toplevel on /)")
    parser.add_argument("--native-routes", metavar="FILE", help="Saved --list-routes output (text or JSON) instead of running native")
    parser.add_argument("--oracle", type=Path, help="Discord-compatible reference checkout (discord-oss e9d908f3); enables oracle mode")
    parser.add_argument("--oracle-ref", help="Git ref for the oracle checkout (default: working tree)")
    parser.add_argument("--oracle-routes-root", action="append", default=[], metavar="[PREFIX=]PATH",
                        help="Route root inside the oracle; repeatable. Default: auto-detect")
    parser.add_argument("--discord-only", action="store_true",
                        help="Oracle mode gate: exit 1 if candidate-only paths are not in the exclusion allowlist")
    parser.add_argument("--allow", action="append", default=[], metavar="PATH",
                        help="Extra Discord-style path to allow with --discord-only (repeatable)")
    parser.add_argument("--show", choices=("missing", "extra", "both"), default="missing",
                        help="Which side of the diff to print (default: missing). In oracle mode missing=candidate-only, extra=oracle-only")
    parser.add_argument("--group", action="store_true", help="Group the primary diff by top-level area")
    parser.add_argument("--include-admin", action="store_true", help="Keep /api/admin routes in the native extra list")
    parser.add_argument("--known-covered", action="append", default=[], metavar="[METHOD] PATH",
                        help="A parameterized upstream route covered by concrete native routes; reported separately, not as missing (repeatable)")
    parser.add_argument("--json", action="store_true", help="Print a machine-readable summary")
    parser.add_argument("--strict", action="store_true", help="Exit 1 when anything is missing")
    args = parser.parse_args(argv)

    repo_root = Path(__file__).resolve().parents[1]
    candidate, files, roots = collect_any(args.upstream, args.git_ref, args.routes_root)
    if not candidate:
        parser.error("No upstream routes were found. Pass --routes-root [PREFIX=]PATH or check the checkout/ref.")

    if args.oracle:
        oracle, oracle_files, oracle_roots = collect_any(args.oracle, args.oracle_ref, args.oracle_routes_root)
        if not oracle:
            parser.error("No oracle routes were found. Pass --oracle-routes-root [PREFIX=]PATH or check the checkout/ref.")
        shared = sorted(set(candidate) & set(oracle))
        candidate_only = sorted(set(candidate) - set(oracle))
        oracle_only = sorted(set(oracle) - set(candidate))
        candidate_paths = {discord_path(path) for _method, path in candidate_only}
        allowed_paths = tuple(canonical(entry) for entry in MEOWCORD_EXCLUSIONS) + tuple(canonical(entry) for entry in args.allow)
        allowed_prefixes = tuple(canonical(entry) for entry in MEOWCORD_TOPLEVEL_EXCLUSIONS)
        permitted, denied = split_allowlist(candidate_paths, allowed_paths, allowed_prefixes)

        if args.discord_only:
            if denied:
                print(f"Discord-authenticity gate FAILED: {len(denied)} candidate-only path(s) are not allowlisted.")
                for path in denied:
                    print(f"  DENY  {path}")
            else:
                print(f"Discord-authenticity gate passed: {len(permitted)} candidate-only path(s), all allowlisted as non-Discord.")
            for path in permitted:
                print(f"  allow {path}  (excluded: not a Discord feature)")
            return 1 if denied else 0

        if args.json:
            print(json.dumps({
                "candidate": str(args.upstream), "oracle": str(args.oracle),
                "candidate_routes": len(candidate), "oracle_routes": len(oracle),
                "shared": len(shared),
                "candidate_only": [f"{method} {path}" for method, path in candidate_only],
                "oracle_only": [f"{method} {path}" for method, path in oracle_only],
                "candidate_only_paths": sorted(candidate_paths),
                "allowlisted_paths": sorted(permitted), "unallowlisted_paths": sorted(denied),
            }, indent=2))
            return 0
        print(f"candidate: {len(candidate):4d} method/path pairs from {Path(args.upstream).resolve()}" + (f" @ {args.git_ref}" if args.git_ref else ""))
        print(f"oracle:    {len(oracle):4d} method/path pairs from {Path(args.oracle).resolve()}" + (f" @ {args.oracle_ref}" if args.oracle_ref else ""))
        print(f"shared:    {len(shared):4d}")
        print(f"candidate-only: {len(candidate_only):4d}  (not in the Discord oracle)")
        print(f"oracle-only:    {len(oracle_only):4d}  (Discord has it, candidate does not)")
        if args.group and candidate_only:
            for area, count in Counter(area_of(path) for _method, path in candidate_only).most_common():
                print(f"  {count:4d}  {area}")
        if args.show in ("missing", "both"):
            for method, path in candidate_only:
                marker = "allow" if discord_path(path) in set(allowed_paths) or any(discord_path(path) == prefix or discord_path(path).startswith(prefix + "/") for prefix in allowed_prefixes) else "NEW  "
                print(f"  {marker} {method:7} {path}")
        if args.show in ("extra", "both"):
            for method, path in oracle_only:
                print(f"  oracle   {method:7} {path}")
        return 0

    native, native_source = load_native(args, repo_root)
    missing = sorted(set(candidate) - set(native))
    known_covered = []
    if args.known_covered:
        known = []
        for entry in args.known_covered:
            head, _, tail = entry.strip().partition(" ")
            if tail and head.upper() in HTTP_METHODS:
                known.append((head.upper(), canonical(tail)))
            else:
                known.append((None, canonical(entry)))
        known_covered = [item for item in missing
                         if any((method is None or method == item[0]) and path == item[1] for method, path in known)]
        missing = [item for item in missing if item not in known_covered]
    extra = sorted(set(native) - set(candidate))
    if not args.include_admin:
        extra = [item for item in extra if not item[1].startswith("/api/admin")]

    if args.json:
        print(json.dumps({
            "upstream": str(args.upstream), "git_ref": args.git_ref, "roots": roots,
            "upstream_routes": len(candidate), "native_routes": len(native),
            "missing": [f"{method} {path}" for method, path in missing],
            "known_covered": [f"{method} {path}" for method, path in known_covered],
            "extra": [f"{method} {path}" for method, path in extra],
        }, indent=2))
    else:
        source = f"{Path(args.upstream).resolve()}" + (f" @ {args.git_ref}" if args.git_ref else "")
        print(f"upstream: {len(candidate):4d} method/path pairs from {source} ({len(files)} files, roots: {', '.join(root for root, _ in roots) or 'inventory'})")
        print(f"native:   {len(native):4d} routes from {native_source}")
        print(f"missing:  {len(missing):4d} (upstream has, native does not)")
        if known_covered:
            print(f"known-covered: {len(known_covered):4d} (parameterized upstream route covered by concrete native routes)")
            for method, path in known_covered:
                print(f"  covered  {method:7} {path}")
        if args.group and missing:
            for area, count in Counter(area_of(path) for _method, path in missing).most_common():
                print(f"  {count:4d}  {area}")
        if args.show in ("missing", "both"):
            for method, path in missing:
                print(f"  missing  {method:7} {path}   <- {candidate[(method, path)]}")
        if args.show in ("extra", "both"):
            print(f"extra:    {len(extra):4d} (native has, upstream does not{'' if args.include_admin else '; /api/admin hidden'})")
            for method, path in extra:
                print(f"  extra    {method:7} {path}")
    return 1 if args.strict and missing else 0


if __name__ == "__main__":
    sys.exit(main())
