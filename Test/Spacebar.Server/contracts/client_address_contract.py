"""Client-address trust-chain contract (X-Forwarded-For).

anonymous /api/ping is an IP-only bucket (RateLimit.ts anonymousRouteLimits). With the
loopback peer trusted (the default), a forwarded address selects its own bucket; with a
trust list that excludes loopback the header is ignored and every request shares the peer
bucket. The right-most untrusted hop is the one a trusted proxy appended, so a forged
left-hand prefix never selects a bucket.

    python Test/Spacebar.Server/contracts/client_address_contract.py --dll <built Spacebar.Server.dll>
"""

import argparse
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from disposable_host import PROJECT, disposable_host

RATE_ENV = {
    "Spacebar__Limits__Rate__Enabled": "true",
    "Spacebar__Limits__Rate__Routes__Ping__Count": "3",
    "Spacebar__Limits__Rate__Routes__Ping__Window": "300",
}


def probe(origin, forwarded):
    headers = {"X-Forwarded-For": forwarded} if forwarded else {}
    try:
        with urlopen(Request(origin + "/api/ping", headers=headers), timeout=15) as response:
            return response.status
    except HTTPError as error:
        return error.code


def run_contract(origin, forwarded_is_honoured):
    for _ in range(3):
        assert probe(origin, "203.0.113.10") == 200
    assert probe(origin, "203.0.113.10") == 429, "the probe bucket never filled"
    second = probe(origin, "203.0.113.11")
    if forwarded_is_honoured:
        assert second == 200, "a trusted proxy must give each forwarded address its own bucket"
        # Right-most untrusted entry wins: the forged left prefix is not the selected bucket.
        assert probe(origin, "198.51.100.1, 203.0.113.10") == 429
    else:
        assert second == 429, "an untrusted peer's forwarded header must be ignored"
    print("PASS: 4 client-address checks" + (" (trusted proxy)" if forwarded_is_honoured else " (untrusted proxy)"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll if args.dll.is_absolute() else (Path.cwd() / args.dll)
    with disposable_host(dll, extra_env=RATE_ENV) as (origin, _datasource):
        run_contract(origin, forwarded_is_honoured=True)
    with disposable_host(dll, extra_env={**RATE_ENV, "Spacebar__Security__TrustedProxies": "10.0.0.0/8"}) as (origin, _datasource):
        run_contract(origin, forwarded_is_honoured=False)
