"""Isolated Litestream to Moto over HTTPS, including cold recovery. Requires moto[server], Selenium and Chromium."""
from pathlib import Path
import os
import hashlib
import json
import sqlite3
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request
import ssl
from selenium import webdriver
from selenium.webdriver.common.keys import Keys
from selenium.webdriver.support.ui import WebDriverWait

dll = Path(sys.argv[1]).resolve(strict=True)
password, phrase = secrets.token_hex(16), secrets.token_hex(24)


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def terminate(process):
    process.terminate()
    process.wait(timeout=30)


def wait_http(url, context=None):
    for _ in range(120):
        try:
            with urllib.request.urlopen(url, timeout=2, context=context) as r:
                if r.status == 200:
                    return
        except OSError:
            time.sleep(.2)
    raise RuntimeError("Local test server did not start")


def check_restore_commands(browser, base, directory):
    browser.execute_cdp_cmd("Browser.grantPermissions", {"origin": base,
        "permissions": ["clipboardReadWrite", "clipboardSanitizedWrite"]})
    blocks = browser.find_elements("css selector", ".recovery-steps .command-block")
    assert len(blocks) == 3
    copied = []
    for block in blocks:
        button = block.find_element("tag name", "button")
        browser.execute_script("arguments[0].scrollIntoView({block:'center'})", button)
        button.click()
        WebDriverWait(browser, 5).until(lambda _: "copied" in block.find_element("css selector", "[role=status]").text)
        command = browser.execute_async_script("navigator.clipboard.readText().then(arguments[0])")
        assert command == block.find_element("tag name", "code").get_attribute("textContent")
        copied.append(command)
    assert copied[0] == "docker compose pull manager"
    assert copied[2] == "docker compose up -d --no-build --wait"
    # Substitute a local shell function for Docker. Capture the arguments and binary stdin.
    stub = r"""docker() { printf '%s\n' "$@" > args; cat > input; }
"""
    with tempfile.TemporaryDirectory(dir=directory) as tmp:
        work = Path(tmp)
        kit = b"TCM1\x00\xff\n"
        (work/"manager-recovery.tcm").write_bytes(kit)
        secret = r"  synthetic $value\with spaces  "
        for stamp in ["", "2026-01-15T14:30:00Z"]:
            subprocess.run(["bash", "-c", stub + copied[1]], input=f"{stamp}\n{secret}\n".encode(),
                           cwd=work, check=True, timeout=5)
            expected = "compose run --rm --no-deps -T manager --recover".split()
            assert (work/"args").read_text().splitlines() == expected + ([stamp] if stamp else [])
            assert (work/"input").read_bytes() == secret.encode() + b"\n" + kit
    print("PASS clipboard and Bash recovery commands for latest and point-in-time restore")


def run(directory, endpoint):
    base = "http://127.0.0.1:" + str(port())
    data = directory / "data"
    env = dict(os.environ, TALOS_MANAGER_HOME=str(data), TALOS_MANAGER_KEYS=str(directory / "keys"),
               ASPNETCORE_URLS=base, TALOS_MANAGER_KEYCHAIN="off")
    command = ["dotnet", str(dll)]
    options = webdriver.ChromeOptions()
    options.binary_location = shutil.which("google-chrome") or shutil.which("chromium")
    options.add_experimental_option("prefs", {"download.default_directory": str(directory)})
    for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--window-size=1440,1600"]:
        options.add_argument(flag)
    with webdriver.Chrome(options=options, service=webdriver.ChromeService(shutil.which("chromedriver"))) as browser:
        wait = WebDriverWait(browser, 40)

        def visible(text):
            wait.until(lambda b: text in (b.execute_script("return document.body?.innerText") or ""))

        def node(tag, label):
            return wait.until(lambda b: b.find_element("xpath", f'//{tag}[contains(.,"{label}")]'))

        def click(tag, label):
            e = node(tag, label)
            browser.execute_script("arguments[0].scrollIntoView({block:'center'})", e)
            e.click()

        def field(label):
            return node("label", label).find_element("tag name", "input")

        def login():
            wait_http(base + "/healthz")
            browser.get(base + "/login")
            if (data / "setup-token").exists():
                browser.find_element("id", "token").send_keys((data / "setup-token").read_text().strip())
                browser.find_element("id", "confirm").send_keys(password)
            browser.find_element("id", "password").send_keys(password)
            browser.find_element("css selector", "button.primary").click()
            visible("Backups")
            browser.get(base + "/backups")
            visible("Test bucket access")

        app = subprocess.Popen(command, env=env)
        try:
            login()
            click("summary", "Start a fresh manager")
            check_restore_commands(browser, base, directory)
            click("summary", "Start a fresh manager")
            for label, value in [("Bucket", "example-backups"), ("Custom endpoint", endpoint),
                                 ("Access key ID", "example"), ("Secret access key", "test-only-$value")]:
                field(label).send_keys(value)
            region = field("Region")
            region.send_keys(Keys.CONTROL, "a", Keys.NULL, Keys.BACKSPACE)
            assert region.get_attribute("value") == ""
            click("summary", "Private S3")
            browser.find_element("tag name", "textarea").send_keys((directory / "cert").read_text())
            field("path-style").click()
            field("Stream the manager").click()
            for button, result in [("Test bucket access", "Bucket listing succeeded"),
                                   ("Save backup settings", "Settings saved")]:
                field("Local administrator password").send_keys(password)
                click("button", button)
                visible(result)
            assert field("Region").get_attribute("value") == "us-east-1"
            time.sleep(2)
            click("button", "Sync now")
            visible("Remote sync confirmed")
            click("summary", "Manual Litestream")
            click("button", "Create snapshot")
            visible("Snapshot completed")
            click("button", "List snapshots")
            visible("Latest full snapshots")
            click("button", "Test this point")
            visible("Historical copy verified")
            time.sleep(1)
            restore_time = time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime())
            click("summary", "Test point-in-time")
            browser.execute_script("arguments[0].value=arguments[1]; arguments[0].dispatchEvent(new Event('change',{bubbles:true}))",
                                   field("Recovery time"), restore_time)
            click("button", "Verify selected time")
            visible("Historical copy verified for " + restore_time + "Z")
            click("summary", "Disaster recovery")
            instructions = browser.find_element("css selector", 'form[action="/backups/kit"] p').text
            assert "S3 connection settings" in instructions and "encryption keys" in instructions
            assert "macOS" not in instructions and "Keychain" not in instructions
            for name, value in [("password", password), ("phrase", phrase), ("confirm", phrase)]:
                browser.find_element("css selector", f'form[action="/backups/kit"] input[name="{name}"]').send_keys(value)
            click("button", "Download recovery kit")
            kit = directory / "manager-recovery.tcm"
            wait.until(lambda _: kit.exists())
            assert kit.read_bytes().startswith(b"TCM1") and b"test-only" not in kit.read_bytes()

            # Seed only the temporary manager and local Moto bucket with a fixture
            # carrying the etcd SHA-256 trailer. This is not a live etcd database.
            stream = node("code", "/manager.db").text.split("/")[-2]
            now = int(time.time())
            key = f"talos-manager/{stream}/etcd/42/{now}-{secrets.token_hex(16)}.snapshot"
            destination = hashlib.sha256("\n".join([endpoint, "us-east-1", "example-backups",
                                                    "talos-manager", "True"]).encode()).hexdigest()
            pages = bytes(8192)
            raw = pages + hashlib.sha256(pages).digest()
            sha = hashlib.sha256(raw).hexdigest()
            with urllib.request.urlopen(urllib.request.Request(endpoint + "/example-backups/" + key,
                                                               data=raw, method="PUT", headers={"Content-Type": "application/octet-stream"}),
                                        context=context, timeout=8):
                pass
            with sqlite3.connect(data / "manager.db") as connection:
                connection.execute("INSERT INTO EtcdCopies VALUES(?,?,?,?,?)", (stream, 42, now, key, "Verified"))
                connection.execute("INSERT INTO EtcdIntegrity VALUES(?,?,?,?,?,?,?,?)",
                                   (key, destination, "example", "192.0.2.1", "v1.14.8", "1.37.1", len(raw), sha))
            browser.refresh()
            visible("Tested recovery point")
            visible(restore_time.replace("T", " ") + "Z")
            click("summary", "Recover Kubernetes")
            click("summary", "example ·")
            visible("No matching managed deployment")
            entry = browser.find_element("css selector", 'form[action="/backups/etcd"] input[name="password"]')
            entry.send_keys(password)
            click("button", "Download recovery record")
            record = directory / f"etcd-42-{now}.json"
            wait.until(lambda _: record.exists())
            metadata = json.loads(record.read_bytes())
            assert metadata["Digest"] == sha and "test-only" not in record.read_text()
            click("button", "Verify and download snapshot")
            snapshot = record.with_suffix(".snapshot")
            wait.until(lambda _: snapshot.exists())
            assert snapshot.read_bytes() == raw
            with sqlite3.connect(data / "manager.db") as connection:
                actions = [r[0] for r in connection.execute("SELECT Action FROM AuditEvents WHERE Category IN ('Backup','Download')")]
            assert "Confirmed manual database sync" in actions and "Saved backup settings revision 1" in actions
            assert "Confirmed Litestream Snapshot" in actions and any(a.startswith("Confirmed historical restore check") for a in actions)
            assert "Issued snapshot record" in actions and any(a.startswith("Issued verified etcd snapshot") for a in actions)
            assert all(password not in a and phrase not in a and "test-only" not in a for a in actions)
            browser.set_window_size(390, 844)
            assert browser.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
            browser.set_window_size(1440, 1600)

            # Both commands must work while the server holds its database lock.
            checked = subprocess.run(command + ["--verify-etcd", str(snapshot), sha], env=env, timeout=20)
            assert checked.returncode == 0
            downloaded = directory / "operator.snapshot"
            for succeeds in [True, False]:
                response = subprocess.run(command + ["--fetch-etcd", str(record), str(downloaded)], env=env,
                                          input=(phrase + "\n").encode() + kit.read_bytes(), timeout=20)
                assert (response.returncode == 0) == succeeds and downloaded.read_bytes() == raw
            changed = bytes([1]) + raw[1:]
            snapshot.write_bytes(changed)
            assert subprocess.run(command + ["--verify-etcd", str(snapshot), hashlib.sha256(changed).hexdigest()],
                                  env=env, timeout=20).returncode != 0
            print("PASS admin snapshot and JSON downloads, CLI kit retrieval, offline verification and overwrite refusal")
        finally:
            terminate(app)
        app = subprocess.Popen(command, env=env)
        try:
            login()
            time.sleep(2)
            click("button", "Verify restore")
            visible("Restored, integrity checked")
        finally:
            terminate(app)

        data = directory / "new"
        env.update(TALOS_MANAGER_HOME=str(data), TALOS_MANAGER_KEYS=str(directory / "new-keys"))
        past = dict(env, TALOS_MANAGER_HOME=str(directory / "past"), TALOS_MANAGER_KEYS=str(directory / "past-keys"))
        subprocess.run(command + ["--recover", restore_time + "Z"], env=past, timeout=60, check=True,
                       input=(phrase + "\n").encode() + kit.read_bytes())
        for key, success in [("incorrect", False), (phrase, True), (phrase, False)]:
            code = subprocess.run(command + ["--recover"], env=env, timeout=60,
                                  input=(key + "\n").encode() + kit.read_bytes()).returncode
            assert (code == 0) == success
        app = subprocess.Popen(command, env=env)
        try:
            login()
            visible("Database streaming off")
            assert not (data / "setup-token").exists()
        finally:
            terminate(app)
        print("PASS S3 private CA, sync, snapshot, restart, restore, invalid kit, overwrite refusal and recovered login")


with tempfile.TemporaryDirectory(prefix="manager-s3-") as folder:
    root = Path(folder)
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                    "-keyout", "key", "-out", "cert"], cwd=root, check=True, stderr=subprocess.DEVNULL)
    p = str(port())
    service = subprocess.Popen(["moto_server", "-H", "127.0.0.1", "-p", p, "-c", "cert", "-k", "key"],
                               cwd=root, stderr=subprocess.DEVNULL)
    try:
        endpoint = "https://127.0.0.1:" + p
        context = ssl.create_default_context(cafile=str(root / "cert"))
        wait_http(endpoint, context)
        with urllib.request.urlopen(urllib.request.Request(endpoint + "/example-backups", method="PUT"), context=context):
            pass
        if len(sys.argv) > 2:
            subprocess.run(["dotnet", sys.argv[2], "--check-s3", p, str(root / "cert")], check=True, timeout=60)
        run(root, endpoint)
    finally:
        terminate(service)
