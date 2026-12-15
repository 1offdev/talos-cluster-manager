"""Run only against a fresh Checks --browser --access instance."""
from pathlib import Path
import secrets
import io
import json
import zipfile
import base64
from selenium.webdriver.support.ui import Select
import sys

from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait
from selenium.webdriver.support import expected_conditions as ec

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
base = "http://localhost:5087"
admin = secrets.token_hex(16)
password = secrets.token_hex(16)
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
             "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"]:
    options.add_argument(flag)


def browser():
    return webdriver.Chrome(options=options, service=Service("/usr/bin/chromedriver"))


def element(b, selector):
    return WebDriverWait(b, 8).until(lambda d: d.find_element("css selector", selector))


def wait(b, text):
    WebDriverWait(b, 12).until(lambda d: text in (d.execute_script("return document.body?.innerText") or ""))


def submit(b, form):
    old = element(b, "body")
    element(b, f'form[action="{form}"] button[type=submit]').click()
    WebDriverWait(b, 8).until(ec.staleness_of(old))



def signin(b, account, secret):
    b.get(base)
    if account:
        element(b, "#login-user").send_keys(account)
    element(b, "#password").send_keys(secret)
    submit(b, "/session")


with browser() as owner, browser() as user:
    owner.set_window_size(1440, 940)
    owner.get(base)
    token = (root / "setup-token").read_text().strip()
    element(owner, "#token").send_keys(token)
    element(owner, "#password").send_keys(admin)
    element(owner, "#confirm").send_keys(admin)
    submit(owner, "/session")
    owner.get(base + "/logs")
    wait(owner, "Live")
    wait(owner, "CLI checks passed")
    assert element(owner, '#navigation [aria-current=page]').text == "Logs"

    def fail():
        signin(user, "", password)
        wait(user, "Sign-in failed")
        return element(user, "[role=alert] code").text

    def click(text):
        owner.find_element("xpath", f'//main//button[normalize-space(.)="{text}"]').click()

    def inspect(name):
        assert owner.execute_script("return document.documentElement.scrollWidth <= innerWidth")
        owner.save_screenshot(str(root / (name + ".png")))
        if len(sys.argv) > 2:
            owner.execute_script(Path(sys.argv[2]).read_text())
            issues = owner.execute_async_script("""
                const done = arguments[0];
                axe.run({runOnly:{type:'tag',values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}})
                    .then(r => done(r.violations.map(v => [v.id, v.nodes.map(n => n.target)])));
            """)
            assert not issues, (name, issues)

    ref = fail()
    wait(owner, ref)
    click("Pause")
    second = fail()
    assert second not in element(owner, "main").text
    click("Resume")
    wait(owner, second)
    click(ref)
    assert second not in element(owner, "main").text
    click("Clear filters")
    wait(owner, second)
    print("PASS live delivery, correlation, pause, catch-up and filtering", flush=True)
    owner.set_window_size(1440, 940)
    Select(element(owner, "#appearance")).select_by_value("dark")
    inspect("log-dark")
    click("Log settings")
    wait(owner, "Minimum level")
    fields = owner.find_elements("css selector", ".log-fields select")
    Select(fields[1]).select_by_value("1")
    wait(owner, "Remove files")
    assert not owner.find_element("xpath", '//button[.="Save settings"]').is_enabled()
    for box in owner.find_elements("css selector", "#log-settings input"):
        box.click()
    inspect("log-settings")
    click("Save settings")
    wait(owner, "Debug until")
    wait(owner, "Log settings saved")
    assert json.loads((root/"logs/settings.json").read_text())["fileMiB"] == 1
    owner.set_window_size(320, 850)
    Select(element(owner, "#appearance")).select_by_value("light")
    inspect("log-mobile")
    owner.get(base + "/logs?ref=" + ref)
    wait(owner, ref)
    assert second not in element(owner, "main").text
    data = owner.execute_async_script("""
        const done = arguments[0];
        fetch('/logs/support').then(r => r.blob()).then(b => {
            const reader = new FileReader();
            reader.onload = () => done(reader.result.split(',')[1]);
            reader.readAsDataURL(b);
        });
    """)
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(data))) as archive:
        assert set(archive.namelist()) == {"events.json", "manager.json"}
        evidence = archive.read("events.json").decode() + archive.read("manager.json").decode()
        assert ref in evidence and second in evidence
    disk = (root / "logs/manager.jsonl").read_text()
    assert ref in disk
    assert not any(secret in evidence + disk for secret in [token, admin, password])
    print("PASS settings, retention confirmation, debug, reference link, sanitized support ZIP and disk log", flush=True)
    owner.set_window_size(1280, 840)
    owner.switch_to.new_window("tab")
    owner.get(base + "/security")
    submit(owner, "/logout")
    owner.close()
    owner.switch_to.window(owner.window_handles[0])
    fail()
    wait(owner, "Sign in again as an administrator")
    assert ref not in element(owner, "main").text
    print("PASS live session revocation", flush=True)
