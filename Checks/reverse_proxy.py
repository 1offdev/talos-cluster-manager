"""Linux loopback test with Nginx or Traefik, Chromium, Selenium and the isolated Checks host."""
import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import tempfile
import time
import sys
from selenium import webdriver
from selenium.webdriver.support.ui import WebDriverWait

traefik = "--traefik" in sys.argv
repo = Path(__file__).resolve().parents[1]
host = "manager.example.org:5443"
origin = "https://" + host


def backend(peer, authority, scheme, path="/login", reason=None):
    conn = http.client.HTTPConnection("::1" if ":" in peer else "127.0.0.1", 5098, timeout=3, source_address=(peer, 0))
    try:
        conn.request("GET", path, headers={"Host": authority, "X-Forwarded-Proto": scheme,
                                          "X-Forwarded-Host": host, "X-Forwarded-For": "127.0.0.1"})
        response = conn.getresponse()
        if reason:
            assert response.getheader("Cache-Control") == "no-store"
            message = response.read().decode()
            assert reason in message and response.getheader("X-Request-ID") in message, message
        return response.status
    finally:
        conn.close()


def browser_check(root, pin):
    options = webdriver.ChromeOptions()
    options.binary_location = shutil.which("chromium")
    options.set_capability("goog:loggingPrefs", {"performance": "ALL"})
    for arg in ["--headless", "--no-sandbox", "--no-proxy-server", "--disable-background-networking",
                "--host-resolver-rules=MAP manager.example.org 127.0.0.1, MAP * ~NOTFOUND",
                "--ignore-certificate-errors-spki-list=" + pin]:
        options.add_argument(arg)
    with webdriver.Chrome(options=options, service=webdriver.ChromeService(shutil.which("chromedriver"))) as d:
        d.execute_cdp_cmd("WebAuthn.enable", {})
        d.execute_cdp_cmd("WebAuthn.addVirtualAuthenticator", {"options": {
            "protocol": "ctap2", "transport": "internal", "hasResidentKey": True,
            "hasUserVerification": True, "isUserVerified": True, "automaticPresenceSimulation": True}})
        wait = WebDriverWait(d, 12)
        def element(selector):
            return wait.until(lambda b: b.find_element("css selector", selector))
        def button(text):
            wait.until(lambda b: b.find_element("xpath", f'//button[normalize-space(.)="{text}"]')).click()
        password = secrets.token_hex(20)
        d.get(origin + "/login")
        assert d.execute_script("return [...document.querySelectorAll('link[rel=stylesheet]')].every(link => link.sheet)")
        element("#token").send_keys((root/"setup-token").read_text().strip())
        element("#password").send_keys(password)
        element("#confirm").send_keys(password)
        button("Create administrator")
        element("#vc-password")
        assert d.get_cookie("TalosManager")["secure"]
        events = [json.loads(e["message"])["message"] for e in d.get_log("performance")]
        assert any(e["method"] == "Network.webSocketCreated" and
                   e["params"]["url"].startswith("wss://" + host + "/_blazor") for e in events)
        assert any(e["method"] == "Network.webSocketHandshakeResponseReceived" and
                   e["params"]["response"]["status"] == 101 for e in events)
        if element("#menu-toggle").is_displayed():
            element("#menu-toggle").click()
        element('a[href="/security"]').click()
        assert element("#origin").get_attribute("value") == origin
        assert element(".command-block code").text == origin + "/signin-oidc"
        d.get(origin + "/my-security")
        element("#passkey-name").send_keys("Proxy check")
        element("#passkey-password").send_keys(password)
        button("Add passkey")
        element('form[data-passkey="remove"]')
        d.get(origin + "/security")
        for key, value in [("issuer", "https://identity.example.invalid"), ("client", "test"),
                           ("secret", "test"), ("subject", "approved"), ("sso-password", password)]:
            element("#" + key).send_keys(value)
        button("Enable SSO")
        wait.until(lambda b: "Sign-in settings saved" in (b.execute_script("return document.body?.innerText") or ""))
        d.get(origin + "/")
        for selector in ["#passkey-login", 'form[action="/sso"] button']:
            element("#vc-password")
            button("Sign out")
            element(selector).click()
            element("#vc-password")
        print("PASS proxy TLS, secure cookie, Blazor WSS, passkey enrollment/login and OIDC callback")


with tempfile.TemporaryDirectory() as folder:
    work = Path(folder)
    cert = work/"cert.pem"
    key = work/"key.pem"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=manager.example.org", "-addext", "subjectAltName=DNS:manager.example.org",
                    "-keyout", key, "-out", cert], check=True, capture_output=True)
    public = subprocess.check_output(["openssl", "pkey", "-in", key, "-pubout", "-outform", "DER"])
    pin = base64.b64encode(hashlib.sha256(public).digest()).decode()
    config = (repo/"examples/nginx.conf").read_text().replace("listen 443", "listen 127.0.0.1:5443")
    config = config.replace("/etc/nginx/tls/fullchain.pem", str(cert)).replace("/etc/nginx/tls/privkey.pem", str(key))
    config = config.replace("127.0.0.1:5080", "127.0.0.1:5098")
    (work/"nginx.conf").write_text("daemon off; pid nginx.pid; events {} http { client_body_temp_path body; "
        "proxy_temp_path proxy; fastcgi_temp_path fast; uwsgi_temp_path uwsgi; scgi_temp_path scgi; " + config + "}")
    env = dict(os.environ, TALOS_MANAGER_PUBLIC_ORIGIN=origin, TALOS_MANAGER_TRUSTED_PROXIES="127.0.0.1")
    def launch():
        flags = ["--dual-stack"] if socket.has_ipv6 and Path("/proc/net/if_inet6").exists() else []
        return subprocess.Popen(["dotnet", "run", "--no-build", "-c", "Release", "--project", "Checks",
                                 "--", "--browser", "--oidc", *flags], cwd=repo, env=env, stdout=subprocess.PIPE, text=True)

    def ready(server):
        root = Path(server.stdout.readline().strip())
        assert root.name.startswith("manager-check-")
        for attempt in range(100):
            try:
                assert backend("127.0.0.1", "localhost", "http", "/healthz") == 200
                break
            except ConnectionRefusedError:
                time.sleep(.1)
        assert server.poll() is None and (root/"setup-token").is_file()
        return root

    if socket.has_ipv6 and Path("/proc/net/if_inet6").exists():
        server = launch()
        try:
            ready(server)
            assert backend("127.0.0.1", host, "https") == 200
            assert backend("::1", host, "https", reason="Untrusted IPv6") == 400
        finally:
            server.terminate()
            server.wait(timeout=20)
        env["TALOS_MANAGER_TRUSTED_PROXIES"] = "127.0.0.1,::1"

    server = launch()
    try:
        root = ready(server)
        if "::1" in env["TALOS_MANAGER_TRUSTED_PROXIES"]:
            assert backend("::1", host, "https") == 200
            print("PASS IPv6 rejected with IPv4-only trust and accepted with both proxy addresses")
        assert backend("127.0.0.2", host, "https", reason="Untrusted IPv4") == 400
        assert backend("127.0.0.1", "other.example.org", "https", reason="Host or port") == 400
        assert backend("127.0.0.1", host, "http", reason="X-Forwarded-Proto") == 400
        print("PASS health probe and rejection of untrusted proxy, wrong host and plain HTTP")
        if traefik:
            dynamic = (repo/"examples/traefik.yml").read_text().replace("talos-manager:5080", "127.0.0.1:5098")
            dynamic += f"\ntls:\n  certificates:\n    - certFile: {cert}\n      keyFile: {key}\n"
            (work/"dynamic.yml").write_text(dynamic)
            command = ["traefik", "--entrypoints.websecure.address=127.0.0.1:5443",
                       "--global.checknewversion=false", "--global.sendanonymoususage=false",
                       "--providers.file.filename=" + str(work/"dynamic.yml")]
        else:
            command = ["nginx", "-e", "stderr", "-p", folder, "-c", str(work/"nginx.conf")]
        proxy = subprocess.Popen(command, cwd=work)
        try:
            time.sleep(.25)
            assert proxy.poll() is None
            browser_check(root, pin)
        finally:
            proxy.terminate()
            proxy.wait(timeout=10)
    finally:
        server.terminate()
        server.wait(timeout=20)
