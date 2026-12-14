"""Run against a fresh Checks --browser --machine instance only."""
import sqlite3
import sys
from pathlib import Path
from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait, Select

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "test-password").is_file()
base = "http://127.0.0.1:5096"
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
             "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"]:
    options.add_argument(flag)

with webdriver.Chrome(options=options, service=Service("/usr/bin/chromedriver")) as browser:
    def element(path):
        return WebDriverWait(browser, 8).until(lambda b: b.find_element("xpath", path))

    def wait(text):
        WebDriverWait(browser, 15).until(lambda b: text in (b.execute_script("return document.body?.innerText") or ""))
        print("PASS", text, flush=True)

    def click(path):
        el = element(path)
        browser.execute_script("arguments[0].scrollIntoView({block:'center'})", el)
        el.click()

    try:
        browser.set_window_size(1320, 890)
        browser.get(base)
        element("//*[@id='password']").send_keys((root / "test-password").read_text())
        click("//form[@action='/session']/button[@type='submit']")
        click("//button[normalize-space()='Configuration']")
        wait("Machine configuration and drift")
        Select(element("//select[option='Choose a VM']")).select_by_value("vm-1")
        click("//button[contains(.,'Inspect live')]")
        wait("Matches the recorded configuration")
        wait("workload=alpha")
        assert "sensitive-value" not in browser.page_source
        element("//label[contains(.,'New value')]/input").send_keys("beta")
        element("//label[contains(.,'Type demo-cp1 to confirm')]/input").send_keys("demo-cp1")
        click("//button[contains(.,'Queue label change')]")
        wait("Verified workload change")
        click("//button[normalize-space()='Configuration']")
        wait("Machine configuration and drift")
        Select(element("//select[option='Choose a VM']")).select_by_value("vm-1")
        click("//button[contains(.,'Inspect live')]")
        wait("workload=beta")
        click("//summary[contains(.,'Version history')]")
        wait("workload=alpha")
        click("//button[contains(.,'Review label rollback')]")
        wait("Review label rollback on demo-cp1")
        assert [e.text for e in browser.find_elements("xpath", "//tr[td='workload']/td")] == ["workload", "beta", "alpha"]
        assert not element("//button[contains(.,'Queue label rollback')]").is_enabled()
        click("//button[contains(.,'Cancel rollback')]")
        wait("Edit a KubeNodeConfig label")
        click("//button[contains(.,'Review label rollback')]")
        element("//label[contains(.,'Type ROLLBACK demo-cp1')]/input").send_keys("ROLLBACK demo-cp1")
        click("//button[contains(.,'Queue label rollback')]")
        wait("Verified label rollback")
        click("//button[normalize-space()='Configuration']")
        wait("Machine configuration and drift")
        Select(element("//select[option='Choose a VM']")).select_by_value("vm-1")
        click("//button[contains(.,'Inspect live')]")
        wait("workload=alpha")
        wait("Version history · 3")
        with sqlite3.connect(root / "manager.db") as db:
            rows = db.execute("SELECT Actor,Action FROM AuditEvents WHERE JobId=1").fetchall()
            assert any(a == "admin" and "Roll back labels" in b for a, b in rows)
            assert any(a == "system:configuration" and "Verified label rollback" in b for a, b in rows)
            assert not any(x in str(rows) for x in ["sensitive-value", "alpha", "beta"])
        print("PASS reviewed label rollback, cancellation, history and audit", flush=True)
        template = browser.execute_async_script("""
            const done = arguments[0];
            fetch('/template/1').then(r => r.text()).then(done);
        """)
        assert "talos-manager/v1" in template and "sensitive-value" not in template and "192.0.2" not in template
        click("//button[contains(.,'New cluster')]")
        wait("Cluster settings")
        click("//summary[contains(.,'Clone configuration')]")
        Select(element("//select[option='Choose a cluster']")).select_by_value("1")
        click("//button[contains(.,'Clone configuration')]")
        wait("Configuration copied")
        name = element("//*[@id='name']").get_attribute("value")
        assert name != "machine-test" and element("//*[@id='vip']").get_attribute("value") == ""
        file = root / "test.yaml"
        file.write_text(template)
        element("//input[@type='file']").send_keys(str(file))
        WebDriverWait(browser, 8).until(lambda b: element("//*[@id='name']").get_attribute("value") != name)
        wait("Configuration copied")
        print("PASS configuration edit and history, YAML export, clone and upload")
    except Exception:
        browser.save_screenshot(str(root / "machine-failure.png"))
        print(browser.find_element("tag name", "body").text[-1500:])
        raise
