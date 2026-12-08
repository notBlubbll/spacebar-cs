"""Capture the upstream HTTP responses from a throwaway PostgreSQL cluster, without using any instance configuration."""

import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import URLError

from smoke import http
from chat_contract import capture_chat


REVISION = "e9d908f3d373fe4b18621e6862300739814c600c"
REQUESTS = [
    "/api/ping", "/api/v6/ping", "/api/v10/ping", "/.well-known/spacebar", "/.well-known/spacebar/client",
    "/api/policies/instance", "/api/policies/instance/domains", "/api/gateway", "/api/gateway/bot",
    "/api/experiments", "/api/scheduled-maintenances/upcoming.json", "/api/policies/stats",
    "/api/download", "/api/no-such-route", "/api/policies/instance/limits", "/api/policies/instance/config",
]


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def capture(checkout, output, routes_only=False, paths=None, chat=False):
    if subprocess.check_output(["git", "-C", str(checkout), "rev-parse", "HEAD"], text=True).strip() != REVISION:
        raise ValueError(f"Use the reference checkout at {REVISION}")
    if not (checkout / "dist/api/Server.js").is_file():
        raise ValueError("Compile the reference checkout first (npm run build:src).")
    # Resolve aliases relative to the fixture checkout; bind localhost even on upstream versions that ignore host.
    bootstrap = """
        require('module-alias')(process.cwd()); require('reflect-metadata');
        // Express keeps its route paths but compiles mount prefixes into opaque matchers.
        // Preserve those prefixes while the real application registers its own routers.
        const Router = require('router'); const mounts = new WeakMap(); const use = Router.prototype.use;
        Router.prototype.use = function(...args) {
            const start = this.stack.length; const result = use.apply(this, args);
            for (const layer of this.stack.slice(start)) mounts.set(layer, typeof args[0] === 'string' ? args[0] : '/');
            return result;
        };
        const app = require('express')(); const listen = app.listen.bind(app);
        app.listen = (port, callback) => listen(port, '127.0.0.1', callback);
        const { SpacebarServer } = require('./dist/api/Server.js');
        new SpacebarServer({ app, port: Number(process.env.PORT), host: '127.0.0.1' }).start()
            .then(() => {
                if (!process.env.FIXTURE_ROUTE_FILE) return;
                const routes = new Set();
                const join = (base, suffix) => ('/' + [base,suffix].flatMap(x => x.split('/')).filter(Boolean).join('/'));
                function visit(router, prefix) {
                    for (const layer of router.stack) {
                        if (layer.route) {
                            for (const leaf of [].concat(layer.route.path)) {
                                if (typeof leaf !== 'string') throw Error('Unhandled non-string route');
                                for (const method of Object.keys(layer.route.methods)) routes.add(method.toUpperCase() + ' ' + join(prefix, leaf));
                            }
                        } else if (layer.handle?.stack) {
                            const mount = join(prefix, mounts.get(layer) || '/');
                            if (!['/api/v6','/api/v7','/api/v8','/api/v9','/api/v10'].includes(mount)) visit(layer.handle, mount);
                        }
                    }
                }
                visit(app.router, '');
                require('node:fs').writeFileSync(process.env.FIXTURE_ROUTE_FILE, JSON.stringify([...routes].sort(), null, 2));
            })
            .catch(error => { console.error(error); process.exit(1); });
    """
    with tempfile.TemporaryDirectory(prefix="spacebar-reference-") as temporary:
        tmp = Path(temporary)
        pgdata = tmp / "pgdata"
        pgport = port()
        webport = port()
        origin = f"http://127.0.0.1:{webport}"
        config = tmp / "config.json"
        config.write_text(json.dumps({
            "api": {"endpointPublic": origin + "/api/v9"}, "cdn": {"endpointPublic": origin + "/cdn", "endpointPrivate": origin + "/cdn"},
            "gateway": {"endpointPublic": f"ws://127.0.0.1:{webport}/gateway"}, "general": {"serverName": "localhost"}
        }), encoding="utf-8")
        # Do not inherit database, OAuth, provider, or server settings from the caller.
        env = {k: v for k, v in os.environ.items() if k.upper() in {
            "PATH", "SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "COMSPEC", "HOME", "PATHEXT"
        }}
        env.update(DATABASE=f"postgres://fixture@127.0.0.1:{pgport}/postgres", CONFIG_PATH=str(config),
                   PORT=str(webport), LOG_ROUTES="false", THREADS="1", NODE_ENV="test")
        if routes_only:
            env["FIXTURE_ROUTE_FILE"] = str(tmp / "routes.json")
        subprocess.run(["initdb", "-D", str(pgdata), "-U", "fixture", "-A", "trust", "--no-locale", "--encoding=UTF8"], cwd=tmp, check=True, stdout=subprocess.DEVNULL)
        subprocess.run(["pg_ctl", "-D", str(pgdata), "-o", f"-p {pgport} -h 127.0.0.1", "-l", str(tmp / "pg.log"), "-w", "start"], cwd=tmp, check=True, stdout=subprocess.DEVNULL)
        try:
            with tempfile.TemporaryFile() as log:
                proc = subprocess.Popen(["node", "-e", bootstrap], cwd=checkout, env=env, stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 120
                    while time.monotonic() < deadline and proc.poll() is None:
                        try:
                            if http(origin, "/readyz")[0] == 200 and (not routes_only or (tmp / "routes.json").is_file()):
                                break
                        except (URLError, TimeoutError, OSError):
                            pass
                        time.sleep(0.2)
                    else:
                        log.seek(0)
                        raise RuntimeError("Reference did not start:\n" + log.read().decode(errors="replace")[-3600:])
                    if routes_only:
                        routes = json.loads((tmp / "routes.json").read_bytes())
                        if "GET /api/ping" not in routes or "POST /api/channels/:channel_id/messages" not in routes:
                            raise RuntimeError("Reference inventory is missing known mounted routes")
                        output.write_text(json.dumps({"revision": REVISION, "routes": routes}, indent=2) + "\n", encoding="utf-8")
                        print(f"Captured {len(routes)} mounted method/path pairs at {REVISION[:8]}")
                        return
                    if chat:
                        observed = capture_chat(http, origin)
                        output.write_text(json.dumps(observed, indent=2) + "\n", encoding="utf-8")
                        print(f"Recorded {len(observed)} authenticated workflow observations (identifiers normalized, no credentials)")
                        return
                    observed = {}
                    for path in paths or REQUESTS:
                        status, body = http(origin, path)
                        observed[path] = {"status": status, "body": body.decode() if isinstance(body, bytes) else body}
                    output.write_text(json.dumps(observed, indent=2) + "\n", encoding="utf-8")
                    print(f"Recorded {len(observed)} real reference responses to {output}")
                finally:
                    if proc.poll() is None:
                        proc.terminate()
                        proc.wait(timeout=10)
        finally:
            subprocess.run(["pg_ctl", "-D", str(pgdata), "-m", "fast", "-w", "stop"], cwd=tmp, check=True, stdout=subprocess.DEVNULL)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkout", type=Path, help="Isolated, built upstream checkout, not a deployment installation")
    parser.add_argument("output", type=Path, help="Destination JSON file")
    parser.add_argument("--routes-only", action="store_true", help="Capture actually mounted HTTP method/path pairs instead of replaying response fixtures")
    parser.add_argument("--path", action="append", help="Capture only this GET path (repeat for more); leaves previous fixture sets untouched")
    parser.add_argument("--chat", action="store_true", help="Exercise registration, session identification and a private DM conversation on the disposable TS server")
    args = parser.parse_args()
    if args.path and (args.routes_only or any(not p.startswith("/") or p.startswith("//") for p in args.path)):
        parser.error("--path needs server-relative GET paths and cannot be combined with --routes-only")
    if args.chat and (args.routes_only or args.path):
        parser.error("--chat is a separate fixture")
    capture(args.checkout.resolve(), args.output.resolve(), args.routes_only, args.path, args.chat)
