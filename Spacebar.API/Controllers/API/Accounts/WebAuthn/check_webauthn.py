#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Exercise the HTTP API with Chromium's real WebAuthn API and virtual CTAP2 authenticator.

python -m pip install websocket-client cryptography
python check_webauthn.py PATH/TO/Spacebar.Server.dll

Requires dotnet 11, sqlcmd and Chrome/Edge/Chromium (or set CHROMIUM_PATH). Uses its own
throwaway SQL Server database. Defaults to Windows LocalDB; elsewhere set SQLCMDSERVER
and, for SQL authentication, SQLCMDUSER and SQLCMDPASSWORD.
"""
import argparse
import base64
import json
import os
from pathlib import Path
import queue
import re
import secrets
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid
from contextlib import ExitStack
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import websocket
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec


def chromium_path():
    candidates = [os.environ.get('CHROMIUM_PATH'), shutil.which('chromium'), shutil.which('chromium-browser'),
                  shutil.which('google-chrome'), '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
                  str(Path(os.getenv('PROGRAMFILES', '')) / 'Google/Chrome/Application/chrome.exe'),
                  str(Path(os.getenv('PROGRAMFILES(X86)', '')) / 'Microsoft/Edge/Application/msedge.exe')]
    return next((p for p in candidates if p and Path(p).is_file()), None)


def launch(stack, args, ready, **kwargs):
    process = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors='replace', **kwargs)

    def stop():
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()

    stack.callback(stop)
    started = queue.Queue()

    def drain():
        for line in process.stdout:
            if match := re.search(ready, line):
                started.put(match[1])
        started.put(None)

    threading.Thread(target=drain, daemon=True).start()
    value = started.get(timeout=120)
    if not value:
        raise RuntimeError(f'{Path(args[0]).name} exited before readiness ({process.wait()})')
    return value


class Browser:
    def __init__(self, stack, executable, directory, origin):
        endpoint = launch(stack, [executable, '--headless', '--disable-extensions', '--no-first-run',
                                 '--no-default-browser-check', '--remote-debugging-port=0',
                                 f'--user-data-dir={directory}', 'about:blank'], r'DevTools listening on (ws://\S+)')
        self.ws = websocket.create_connection(endpoint, suppress_origin=True, timeout=25)
        stack.callback(self.ws.close)
        self.sequence = 0
        self.session = None
        target = self.call('Target.createTarget', url='about:blank')['targetId']
        self.session = self.call('Target.attachToTarget', targetId=target, flatten=True)['sessionId']
        self.call('Page.enable')
        self.call('Page.bringToFront')
        self.navigate(origin)
        self.call('WebAuthn.enable')
        self.call('WebAuthn.addVirtualAuthenticator', options=dict(protocol='ctap2', transport='usb',
                  hasResidentKey=True, hasUserVerification=True, isUserVerified=True, automaticPresenceSimulation=True))

    def navigate(self, origin):
        self.call('Page.navigate', url=origin + '/api/auth/location-metadata')
        deadline = time.monotonic() + 15
        while self.evaluate('location.origin') != origin:
            if time.monotonic() > deadline:
                raise RuntimeError('Browser did not reach the test origin')

    def call(self, method, **params):
        self.sequence += 1
        msg = dict(id=self.sequence, method=method, params=params)
        if self.session:
            msg['sessionId'] = self.session
        self.ws.send(json.dumps(msg))
        while True:
            reply = json.loads(self.ws.recv())
            if reply.get('id') == self.sequence:
                if 'error' in reply:
                    raise RuntimeError(f'{method}: {reply["error"]["message"]}')
                return reply['result']

    def evaluate(self, expression):
        reply = self.call('Runtime.evaluate', expression=expression, awaitPromise=True, returnByValue=True, userGesture=True)
        if 'exceptionDetails' in reply:
            raise RuntimeError(reply['exceptionDetails'].get('exception', {}).get('description', 'Browser WebAuthn failed'))
        return reply['result']['value']

    def credential(self, options, create, mediation=None, resident=False):
        # Decode the pinned Spacebar options envelope exactly as a web client does; use the browser's own response serialization.
        # Conditional/passwordless start options carry raw base64url fields, so normalize before atob.
        # A usernameless get() can only find a discoverable credential, so the conditional
        # key is created with residentKey=required (a client-side create option; the
        # server-issued creation options do not request a resident credential).
        mediation_js = ', mediation: ' + json.dumps(mediation) if mediation else ''
        resident_js = "pk.authenticatorSelection = {...(pk.authenticatorSelection || {}), residentKey: 'required'};" if resident else ''
        return self.evaluate('''(async () => {
            const pk = %s;
            const bytes = value => Uint8Array.from(atob(value.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0));
            pk.challenge = bytes(pk.challenge);
            if (pk.user) pk.user.id = bytes(pk.user.id);
            for (const d of pk.allowCredentials ?? pk.excludeCredentials ?? []) d.id = bytes(d.id);
            %s
            const credential = await navigator.credentials.%s({publicKey: pk%s});
            return credential.toJSON();
        })()''' % (json.dumps(options), resident_js, 'create' if create else 'get', mediation_js))


def check(dll):
    executable = chromium_path()
    if not executable or not dll.is_file():
        raise ValueError('Set CHROMIUM_PATH and specify a built Spacebar.Server.dll')
    database = 'SpacebarWebAuthnCheck_' + uuid.uuid4().hex
    server = os.environ.get('SQLCMDSERVER', r'(localdb)\MSSQLLocalDB')
    login = os.environ.get('SQLCMDUSER')

    def sql(db, query):
        auth = ['-U', login] if login else ['-E']
        return subprocess.check_output(['sqlcmd', '-S', server, '-d', db, *auth, '-C', '-b', '-I', '-h', '-1', '-W',
                                        '-l', '60', '-Q', 'SET NOCOUNT ON; ' + query], text=True).strip()

    def quoted(value):
        return '"' + value.replace('"', '""') + '"'

    auth = ('User ID=' + quoted(login) + ';Password=' + quoted(os.environ['SQLCMDPASSWORD'])) if login else 'Integrated Security=true'
    with tempfile.TemporaryDirectory(prefix='webAuthn-') as temp, ExitStack() as stack:
        sql('master', f'CREATE DATABASE [{database}]')
        stack.callback(sql, 'master', f'ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]')
        private = Path(temp) / 'jwt.key'
        key = ec.generate_private_key(ec.SECP521R1())
        private.write_bytes(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        with socket.socket() as port:
            port.bind(('127.0.0.1', 0))
            number = port.getsockname()[1]
        origin = f'http://localhost:{number}'
        env = dict(os.environ, ASPNETCORE_URLS=f'http://127.0.0.1:{number}', Spacebar__WebAuthn__Origin=origin,
                   Spacebar__Auth__PrivateKeyPath=str(private), Logging__LogLevel__Default='Warning',
                   # The ceremony makes many auth calls; rate limiting is covered by its own contracts.
                   Spacebar__Limits__Rate__Enabled='false',
                   ConnectionStrings__Spacebar=f'Server={quoted(server)};Initial Catalog={database};{auth};Encrypt=false')
        env['Logging__LogLevel__Microsoft.Hosting.Lifetime'] = 'Information'
        launch(stack, ['dotnet', str(dll)], r'Now listening on: (http://\S+)', env=env, cwd=temp)
        browser = Browser(stack, executable, Path(temp) / 'browser', origin)

        def api(method, path, status, token=None, body=None):
            headers = {'Content-Type': 'application/json'}
            if token:
                headers['Authorization'] = token
            request = urllib.request.Request(origin + '/api/v9' + path, method=method, headers=headers,
                                             data=None if body is None else json.dumps(body).encode())
            try:
                response = urllib.request.urlopen(request, timeout=20)
            except urllib.error.HTTPError as error:
                response = error
            with response:
                if response.status != status:
                    raise AssertionError(f'{method} {path}: expected {status}, got {response.status}')
                content = response.read()
                return json.loads(content) if content else None

        keys = '/users/@me/mfa/webauthn/credentials'
        password = secrets.token_urlsafe(24)

        def register(name):
            return api('POST', '/auth/register', 200, body=dict(username=name, password=password, consent=True,
                       email=name + '@example.invalid', date_of_birth='2000-01-01'))['token']

        def login_alice():
            return api('POST', '/auth/login', 200, body={'login': 'Alice@example.invalid', 'password': password})

        def finish(ticket, signed, status):
            return api('POST', '/auth/mfa/webauthn', status, body={'ticket': ticket, 'code': json.dumps(signed)})

        alice = register('Alice')
        alice_id = int(api('GET', '/auth/whoami', 200, alice)['id'])
        bob = register('Bobby')
        other_device = login_alice()['token']
        api('POST', keys, 400, alice, {'password': 'incorrect'})
        registration = api('POST', keys, 200, alice, {'password': password})
        creation = json.loads(registration['challenge'])['publicKey']
        assert creation['rp']['id'] == 'localhost' and creation['attestation'] == 'none'
        credential = browser.credential(creation, True, resident=True)
        proof = dict(ticket=registration['ticket'], credential=json.dumps(credential), name='Browser key')
        api('POST', keys, 400, bob, proof)
        api('POST', keys, 400, other_device, proof)
        key = api('POST', keys, 200, alice, proof)
        api('POST', keys, 400, alice, proof)
        assert api('GET', keys, 200, alice) == [key] and set(key) == {'id', 'name'}
        assert api('GET', '/auth/whoami', 400, other_device)['code'] == 40001
        api('DELETE', keys + '/' + key['id'], 204, bob)
        challenge = login_alice()
        assert challenge['mfa'] and challenge['token'] is None
        assertion = browser.credential(json.loads(challenge['webauthn'])['publicKey'], False)
        session = finish(challenge['ticket'], assertion, 200)['token']
        assert int(api('GET', '/auth/whoami', 200, session)['id']) == alice_id
        finish(challenge['ticket'], assertion, 400)

        # Conditional/passwordless (usernameless) success: no user is known at start; the
        # resident credential identifies Alice at finish and a session token is issued.
        # The ticket is single-use: replaying the same ticket + assertion is refused.
        # Headless Edge has no conditional-mediation (autofill) UI for the virtual
        # authenticator, so a conditional get() is refused with NotAllowedError; the
        # identical assertion ceremony is then driven as a plain passwordless get()
        # against the same start ticket (finish endpoint and UV/discoverable logic
        # are shared). The mediation=conditional start options are still asserted.
        for start_path, mediation in (('/auth/conditional/start', 'conditional'),
                                      ('/auth/passwordless/start', None)):
            started = api('POST', start_path, 200)
            envelope = json.loads(started['challenge'])
            assert envelope['publicKey']['userVerification'] == 'required', envelope
            assert envelope.get('mediation') == mediation, envelope
            try:
                assertion = browser.credential(envelope['publicKey'], False, mediation)
            except RuntimeError:
                assert mediation == 'conditional'
                assertion = browser.credential(envelope['publicKey'], False, None)
            done = api('POST', '/auth/conditional/finish', 200,
                       body=dict(ticket=started['ticket'], credential=json.dumps(assertion)))
            assert int(api('GET', '/auth/whoami', 200, done['token'])['id']) == alice_id, done
            api('POST', '/auth/conditional/finish', 400,
                body=dict(ticket=started['ticket'], credential=json.dumps(assertion)))

        outstanding = login_alice()
        assertion = browser.credential(json.loads(outstanding['webauthn'])['publicKey'], False)
        fresh = login_alice()
        finish(fresh['ticket'], assertion, 400)  # genuine, advancing signature counter but different challenge

        # Two trustworthy localhost origins can share an RP ID, but only the configured origin may finish the ceremony.
        class BlankPage(BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_response(200)
                self.end_headers()

            def log_message(self, *args):
                pass

        with ThreadingHTTPServer(('127.0.0.1', 0), BlankPage) as alternate:
            threading.Thread(target=alternate.serve_forever, daemon=True).start()
            try:
                browser.navigate(f'http://localhost:{alternate.server_port}')
                challenge = login_alice()
                assertion = browser.credential(json.loads(challenge['webauthn'])['publicKey'], False)
                finish(challenge['ticket'], assertion, 400)
            finally:
                alternate.shutdown()
        browser.navigate(origin)

        # Independent imported fixture: the TS server persisted only PEM, base64 ID and counter.
        # Obtain the public key from the browser itself, without reading an authenticator private key.
        legacy_options = dict(creation, excludeCredentials=[])
        legacy = browser.credential(legacy_options, True)
        spki = base64.urlsafe_b64decode(legacy['response']['publicKey'] + '===')
        pem = serialization.load_der_public_key(spki).public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()
        key_id = base64.b64encode(base64.urlsafe_b64decode(legacy['rawId'] + '===')).decode()
        imported = secrets.randbits(54) + 1
        sql(database, f"INSERT dbo.security_keys (id,user_id,key_id,public_key,counter,name) VALUES ({imported},{alice_id},'{key_id}','{pem}',0,'Imported')")
        api('DELETE', keys + '/' + key['id'], 204, session)
        challenge = login_alice()
        assertion = browser.credential(json.loads(challenge['webauthn'])['publicKey'], False)
        finish(challenge['ticket'], assertion, 200)
        assert int(sql(database, f'SELECT counter FROM dbo.security_keys WHERE id={imported}')) > 0

        challenge = login_alice()
        assertion = browser.credential(json.loads(challenge['webauthn'])['publicKey'], False)
        auth_data = base64.urlsafe_b64decode(assertion['response']['authenticatorData'] + '===')
        already_seen = int.from_bytes(auth_data[33:37], 'big')
        sql(database, f'UPDATE dbo.security_keys SET counter={already_seen} WHERE id={imported}')
        finish(challenge['ticket'], assertion, 400)

        for setup in [f"UPDATE dbo.users SET data=JSON_MODIFY(data,'$.webauthn_login.expires','2000-01-01') WHERE id={alice_id}",
                      f"INSERT dbo.instance_bans(id,user_id,reason) VALUES (1,{alice_id},'test')"]:
            challenge = login_alice()
            assertion = browser.credential(json.loads(challenge['webauthn'])['publicKey'], False)
            sql(database, setup)
            finish(challenge['ticket'], assertion, 400)
        sql(database, 'DELETE dbo.instance_bans WHERE id=1')
        challenge = login_alice()
        assertion = browser.credential(json.loads(challenge['webauthn'])['publicKey'], False)
        api('DELETE', f'{keys}/{imported}', 204, session)
        finish(challenge['ticket'], assertion, 400)
        assert api('GET', keys, 200, session) == [] and login_alice()['token']
    print('Passed real CTAP2 registration, password-MFA, conditional/passwordless success + replay, imported PEM, origin, ownership, counter, replay, expiry, ban and revocation checks.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('dll', type=Path)
    check(parser.parse_args().dll.resolve())
