"""A disposable loopback identity provider for the browser diagnostics checks."""
import base64
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import ssl
import subprocess
import threading
import time


@contextmanager
def provider(root, par=False):
    def openssl(*args):
        return subprocess.run(["openssl", *args], cwd=root, capture_output=True, check=True).stdout

    openssl("req", "-new", "-nodes", "-x509", "-newkey", "rsa:2048", "-days", "1",
            "-subj", "/CN=Test root", "-addext", "basicConstraints=critical,CA:TRUE",
            "-keyout", "root.key", "-out", "ca.pem")
    openssl("req", "-new", "-nodes", "-newkey", "rsa:2048", "-subj", "/CN=Test provider",
            "-keyout", "server.key", "-out", "server.csr")
    (root / "ext").write_text("subjectAltName=IP:127.0.0.1\nbasicConstraints=CA:FALSE\n")
    openssl("x509", "-req", "-in", "server.csr", "-CA", "ca.pem", "-CAkey", "root.key",
            "-CAcreateserial", "-out", "server.pem", "-extfile", "ext", "-days", "1")
    modulus = openssl("rsa", "-in", "server.key", "-noout", "-modulus").decode().split("=")[1]
    key = {"kty": "RSA", "use": "sig", "kid": "local", "e": "AQAB",
           "n": base64.urlsafe_b64encode(bytes.fromhex(modulus)).decode().rstrip("=")}
    observed = []

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            from urllib.parse import parse_qs
            form = parse_qs(self.rfile.read(int(self.headers["Content-Length"])).decode())
            if self.path == "/realms/example/protocol/openid-connect/token":
                if form.get("grant_type") == ["client_credentials"] and form.get("client_id") == ["directory"] and form.get("client_secret") == ["directory-fixture"]:
                    self.send_response(200)
                    self.end_headers()
                    self.wfile.write(b'{"access_token":"lookup-fixture"}')
                else:
                    self.send_error(401)
                return
            if (self.path == "/par" and form.get("client_secret") == ["sensitive-test-client-secret"]
                    and form.get("code_challenge_method") == ["S256"]):
                observed.append("par")
            self.send_response(401)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps({"error": "invalid_request", "error_description": "private-detail"}).encode())

        def do_GET(self):
            observed.append(self.path)
            if self.path.startswith(("/admin/realms/example/users?", "/scim/v2/Users?")):
                scim = self.path.startswith("/scim")
                expected = "directory-fixture" if scim else "lookup-fixture"
                if self.headers.get("Authorization") != "Bearer " + expected:
                    self.send_error(403)
                    return
                if scim:
                    body = {"Resources": [{"userName": "example", "displayName": "<b>Example</b>",
                                           "id": "other", "externalId": "fixture-user", "active": True},
                                          {"userName": "disabled", "active": False}]}
                else:
                    body = [{"username": "example", "id": "fixture-user", "enabled": True},
                            {"username": "disabled", "id": "second", "enabled": False}]
                self.send_response(200)
                self.end_headers()
                self.wfile.write(json.dumps(body).encode())
                return
            if self.headers.get("Authorization") or self.headers.get("Cookie") or self.headers.get("Content-Length"):
                observed.append("credential")
            if self.path == "/keys":
                body = {"keys": [key]}
            elif self.path.startswith("/delay/"):
                time.sleep(17)
                return
            elif self.path.startswith("/redirect/"):
                self.send_response(302)
                self.send_header("Location", url + "/unexpected")
                self.end_headers()
                return
            else:
                body = {"issuer": url, "authorization_endpoint": url + "/auth",
                        "token_endpoint": url + "/token", "jwks_uri": url + "/keys",
                        "response_types_supported": ["code"]}
                if par:
                    body["pushed_authorization_request_endpoint"] = url + "/par"
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps(body).encode())

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        url = f"https://127.0.0.1:{server.server_port}"
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(root / "server.pem", root / "server.key")
        server.socket = context.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            yield url, (root / "ca.pem").read_text(), observed
        finally:
            server.shutdown()
