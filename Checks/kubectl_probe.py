"""Verify the read-only monitor commands against an isolated HTTPS endpoint."""
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.parse import urlsplit
import json
import ssl
import subprocess
import threading

responses = {"/readyz": b"ok", "/api/v1/nodes": b'{"items":[]}',
             "/apis/metrics.k8s.io/v1beta1/nodes": b'{"items":[]}'}
requests = []


class Probe(BaseHTTPRequestHandler):
    def do_GET(self):
        path = urlsplit(self.path).path
        requests.append(path)
        self.send_response(200 if path in responses else 404)
        self.end_headers()
        self.wfile.write(responses.get(path, b""))


with TemporaryDirectory() as tmp:
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                    "-keyout", "private.key", "-out", "ca.crt"], cwd=tmp, capture_output=True, check=True)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(tmp + "/ca.crt", tmp + "/private.key")
    with HTTPServer(("127.0.0.1", 0), Probe) as server:
        server.socket = ctx.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        url = f"https://127.0.0.1:{server.server_port}"
        Path(tmp, "kubeconfig").write_text(json.dumps({
            "apiVersion": "v1", "kind": "Config",
            "clusters": [{"name": "test", "cluster": {"server": url, "certificate-authority": "ca.crt"}}],
            "contexts": [{"name": "test", "context": {"cluster": "test", "user": "demo"}}],
            "current-context": "test", "users": [{"name": "demo", "user": {"token": "test-only"}}]
        }))
        try:
            for path, expected in responses.items():
                result = subprocess.check_output(["kubectl", "--kubeconfig", "kubeconfig", "--server", url,
                                                  "--cache-dir", tmp + "/cache", "--request-timeout=5s",
                                                  "get", "--raw=" + path], cwd=tmp, timeout=8)
                assert result.strip() == expected
        finally:
            server.shutdown()
        assert requests == list(responses)
        print("PASS verified HTTPS loopback kubectl probes")
