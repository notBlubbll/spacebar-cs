"""Well-known instance metadata (/.well-known/discord-oss) contract.

Starts one disposable SpacebarCheck<random> host with a deterministic regions/registration/Cap
configuration and asserts the document against discord-oss e9d908f3
src/api/util/utility/instanceDiscovery.ts buildInstanceDiscovery.

    python Test/Spacebar.Server/contracts/well_known_contract.py --dll <built Spacebar.Server.dll>
"""

import argparse
import json
from pathlib import Path
from urllib.request import urlopen

from disposable_host import PROJECT, disposable_host

ENV = {
    "Spacebar__regions__default": "alpha",
    "Spacebar__regions__available__0__id": "alpha",
    "Spacebar__regions__available__0__name": "Alpha",
    "Spacebar__regions__available__0__endpoint": "stream.alpha.invalid:443",
    "Spacebar__regions__available__1__id": "beta",
    "Spacebar__regions__available__1__name": "Beta",
    "Spacebar__regions__available__1__endpoint": "stream.beta.invalid:443",
    "Spacebar__regions__available__1__deprecated": "true",
    "Spacebar__regions__available__2__id": "gamma",
    "Spacebar__regions__available__2__name": "Gamma",
    "Spacebar__regions__available__2__endpoint": "stream.gamma.invalid:443",
    "Spacebar__Register__RequireApproval": "true",
    "Spacebar__Register__DateOfBirth__Minimum": "16",
    "Spacebar__Register__JoinReason__Required": "true",
    "Spacebar__Register__JoinReason__MinLength": "5",
    "Spacebar__Register__JoinReason__MaxLength": "50",
    "Spacebar__Security__Captcha__CapMode": "standalone",
    "Spacebar__Security__Captcha__Instance": "https://cap.example.test/",
    "Spacebar__Security__Captcha__Sitekey": "site-key",
    "Spacebar__Security__Captcha__Secret": "secret",
}


def run_contract(origin):
    with urlopen(origin + "/.well-known/discord-oss", timeout=15) as response:
        assert response.status == 200, response.status
        document = json.loads(response.read())
        headers = dict(response.headers)
    assert headers.get("Cache-Control") == "public, max-age=300", headers
    assert document["protocol"] == 1 and document["e2ee"] == {"protocol": 1, "direct_messages": True}, document
    assert document["software"]["name"] == "discord-oss", document["software"]
    # RegionConfiguration.available: deprecated rows are omitted, the configured default is marked.
    assert document["voice"] == {"dave": True, "regions": [
        {"id": "alpha", "name": "Alpha", "endpoint": "stream.alpha.invalid:443", "default": True},
        {"id": "gamma", "name": "Gamma", "endpoint": "stream.gamma.invalid:443", "default": False},
    ]}, document["voice"]
    # RegisterConfiguration defaults plus this host's overrides; captcha is the absolute Cap endpoint.
    assert document["registration"] == {
        "open": True, "invite_required": False, "approval_required": True, "email_required": False,
        "minimum_age": 16, "join_reason": {"required": True, "min_length": 5, "max_length": 50},
        "captcha": {"service": "cap", "sitekey": "site-key", "endpoint": "https://cap.example.test/site-key/"},
    }, document["registration"]
    print("PASS: 1 instance-discovery document (voice regions, captcha, registration)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll if args.dll.is_absolute() else (Path.cwd() / args.dll)
    with disposable_host(dll, extra_env=ENV) as (origin, _datasource):
        run_contract(origin)
