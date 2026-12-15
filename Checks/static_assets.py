"""Check real build and published hosts. Requires Python, Selenium, Chrome and ChromeDriver."""
import gzip
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import signal
import socket
import subprocess
import tempfile
import time
from contextlib import contextmanager
from urllib.request import Request, urlopen

from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait

repo = Path(__file__).resolve().parents[1]


@contextmanager
def host(command, cwd, work):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        base = f"http://127.0.0.1:{sock.getsockname()[1]}"
    env = dict(os.environ, TALOS_MANAGER_KEYCHAIN="off", TALOS_MANAGER_HOME=str(work/"data"), TALOS_MANAGER_KEYS=str(work/"keys"))
    env.pop("ASPNETCORE_ENVIRONMENT", None)
    env.pop("DOTNET_ENVIRONMENT", None)
    server = subprocess.Popen([*command, "--urls", base], cwd=cwd, env=env, start_new_session=True)
    try:
        for _ in range(300):
            if server.poll() is not None:
                raise RuntimeError("Manager exited during startup")
            try:
                with urlopen(base+"/login", timeout=2) as response:
                    if response.status == 200:
                        break
            except OSError:
                time.sleep(.2)
        else:
            raise TimeoutError("Manager failed to start")
        yield base
    finally:
        if server.poll() is None:
            os.killpg(server.pid, signal.SIGTERM)
            server.wait(timeout=30)


def verify_assets(browser, base):
    paths = browser.execute_script("""
        const map = JSON.parse(document.querySelector('script[type=importmap]').textContent);
        const tags = document.querySelectorAll('link[href],script[src]');
        return [...Array.from(tags, t => t.href || t.src), ...Object.values(map.imports),
                ...Object.keys(map.integrity ?? {})].map(p => new URL(p, document.baseURI).pathname);
    """)
    pending = set(paths)
    for filename in ("app.css", "shell.css", "fleet.css", "gitops.css", "progress.css", "provision.css", "appearance.js", "brand.svg", "InterVariable.woff2",
                     "_framework/blazor.web.js", "_framework/blazor.server.js"):
        stem, ext = filename.rsplit(".", 1)
        assert any(re.fullmatch(r"/" + re.escape(stem) + r"\.[a-z0-9]+\." + ext, p)
                   for p in pending), f"Missing fingerprint for {filename}"
    seen = set()
    while pending:
        path = pending.pop()
        seen.add(path)
        for encoding in ("identity", "gzip", "gzip, deflate, br, zstd"):
            request = Request(base+path, headers={"Accept-Encoding": encoding})
            with urlopen(request, timeout=10) as response:
                data = response.read()
                assert response.status == 200 and response.url == request.full_url and data, path
                assert response.headers.get_content_type() != "text/html", path
                if encoding == "identity":
                    original = data
                    if path.endswith(".css"):
                        for ref in re.findall(r'''url\(["']?([^"')]+)''', data.decode()):
                            pending.add("/"+ref.lstrip("/"))
                        pending.difference_update(seen)
                if response.headers.get("Content-Encoding") == "gzip":
                    assert gzip.decompress(data) == original, path
    print(f"PASS {len(seen)} asset URLs across three Accept-Encoding headers")


def verify_browser(base, work, release=None):
    options = webdriver.ChromeOptions()
    options.set_capability("goog:loggingPrefs", {"performance": "ALL", "browser": "ALL"})
    for arg in ("--headless", "--disable-background-networking", "--disable-component-update",
                "--disable-sync", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"):
        options.add_argument(arg)
    if shutil.which("chromium"):
        options.binary_location = shutil.which("chromium")
    if os.getenv("SANDBOX_NAME"):
        options.add_argument("--no-sandbox")
    with webdriver.Chrome(options=options, service=Service(shutil.which("chromedriver"))) as browser:
        browser.get(base+"/login")
        verify_assets(browser, base)
        browser.execute_cdp_cmd("Browser.grantPermissions", {"origin": base,
            "permissions": ["clipboardReadWrite", "clipboardSanitizedWrite"]})
        browser.find_element("css selector", ".token-guide summary").click()
        commands = {
            "Docker Compose": "docker compose exec -T manager cat /state/data/setup-token",
            "Native Linux or macOS": 'cat "${TALOS_MANAGER_HOME:?}/setup-token"',
            "Docker": "docker exec CONTAINER cat /state/data/setup-token",
        }
        for label, command in commands.items():
            button = browser.find_element("css selector", f'button[aria-label="Copy {label} command"]')
            button.click()
            WebDriverWait(browser, 5).until(lambda d: button.find_element("xpath", "../..//*[@role='status']").text == label + " command copied.")
            assert browser.execute_async_script("navigator.clipboard.readText().then(arguments[0])") == command
        browser.execute_script("Object.defineProperty(navigator, 'clipboard', {value: undefined})")
        browser.find_element("css selector", ".command-block button").click()
        assert browser.execute_script("return getSelection().toString()") == commands["Docker Compose"]
        assert "Copy the selected command manually" in browser.find_element("css selector", ".command-block [role=status]").text
        print("PASS setup command clipboard and manual fallback")
        password = secrets.token_hex(20)
        token = (work/"data"/"setup-token").read_text().strip()
        for name, value in (("token", token), ("password", password), ("confirm", password)):
            browser.find_element("id", name).send_keys(value)
        browser.find_element("css selector", "button[type=submit]").click()
        wait = WebDriverWait(browser, 15)
        wait.until(lambda d: d.find_element("id", "vc-password"))
        verify_assets(browser, base)
        version = browser.find_element("css selector", "#navigation .manager-version").get_attribute("textContent")
        prefix = "Talos Cluster Manager version "
        if release:
            assert version == prefix + release, version
        else:
            assert re.fullmatch(r"Source build( · [0-9a-fA-F]{8})?", version.removeprefix(prefix)), version
        print("PASS running version", version)
        panel = browser.find_element("xpath", "//summary[contains(., 'Manager tools')]")
        panel.click()
        assert "Verified" in panel.text
        assert len(panel.find_elements("xpath", "../div/span[@data-status='Ready']")) == 5
        assert urlopen(base+"/healthz", timeout=3).status == 200
        panel.click()
        print("PASS admin CLI versions and health endpoint")
        # A local validation error requires a circuit round trip, without contacting vCenter.
        address = browser.find_element("id", "url")
        address.clear()
        address.send_keys("http://example.invalid/")
        browser.find_element("id", "username").send_keys("test")
        browser.find_element("id", "vc-password").send_keys("synthetic")
        browser.find_element("css selector", "fieldset button[type=submit]").click()
        wait.until(lambda d: "Enter an HTTPS" in d.find_element("css selector", ".error").text)
        events = [json.loads(item["message"])["message"] for item in browser.get_log("performance")]
        sockets = {e["params"]["requestId"] for e in events if e["method"] == "Network.webSocketCreated"
                   and "/_blazor" in e["params"]["url"]}
        assert any(e["method"] == "Network.webSocketHandshakeResponseReceived"
                   and e["params"]["requestId"] in sockets and e["params"]["response"]["status"] == 101
                   for e in events), "Missing Blazor WebSocket upgrade"
        requests = [(e["params"]["response"]["status"], e["params"]["response"]["url"].split("?")[0])
                    for e in events if e["method"] == "Network.responseReceived"]
        failures = [(code, path) for code, path in requests if code >= 400]
        assert not failures, failures
        assert not any(e["level"] == "SEVERE" for e in browser.get_log("browser"))
        print("PASS Blazor WebSocket HTTP 101 and interactive validation")
        browser.get(base + "/security")
        wait.until(lambda d: d.find_element("id", "sso-test").is_enabled())
        verify_assets(browser, base)
        browser.get(base + "/logs")
        wait.until(lambda d: "CLI checks passed" in d.find_element("css selector", "main").text)
        print("PASS SSO script and live manager log")


with tempfile.TemporaryDirectory() as temp:
    root = Path(temp)
    with host(["dotnet", "run", "--project", "Manager"], repo, root/"build") as url:
        verify_browser(url, root/"build")
    output = root/"publish"
    release = "v0.0.0-preview.42"
    subprocess.run(["dotnet", "publish", "Manager", "-c", "Release", "-o", output,
                    "--artifacts-path", root/"artifacts", f"-p:ManagerRelease={release}"], cwd=repo, check=True)
    # Launch from a different directory to catch accidental reliance on the shell's cwd.
    with host(["dotnet", output/"Manager.dll"], root, root/"published") as url:
        verify_browser(url, root/"published", release)
