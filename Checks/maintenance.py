"""Run against a fresh Checks --browser --maintenance instance only."""
import sys
from pathlib import Path
from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait, Select

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "test-password").is_file()
base = "http://127.0.0.1:5095"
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
        browser.get(base)
        element("//*[@id='password']").send_keys((root / "test-password").read_text())
        click("//form[@action='/session']/button[@type='submit']")
        wait("Cluster maintenance")
        click("//*[@id='restore-inspection']/summary")
        click("//button[contains(.,'Compare VM inventory')]")
        wait("1 of 2 VM identities matched")
        wait("Hold changes.")
        click("//*[@id='restore-inspection']/summary")
        summary = "//summary[contains(.,'Cluster maintenance')]"

        def select(action, worker=None):
            if not element(summary + "/..").get_attribute("open"):
                click(summary)
            wait("Operation")
            Select(element("//label[contains(.,'Operation')]/select")).select_by_visible_text(action)
            if worker:
                Select(element("//label[contains(.,'Virtual machine')]/select")).select_by_value(worker)

        def confirm(action, name="machine-test"):
            wait("Type " + name + " to confirm")
            button = "//button[normalize-space(.)='" + action + "']"
            assert not element(button).is_enabled()
            click("//label[contains(.,'disruption risk')]/input")
            element("//label[contains(.,'Type " + name + " to confirm')]/input").send_keys(name)
            WebDriverWait(browser, 5).until(lambda b: element(button).is_enabled())
            click(button)

        select("Upgrade Kubernetes to 1.37.1")
        click("//button[contains(.,'Check maintenance readiness')]")
        confirm("Upgrade Kubernetes to 1.37.1")
        wait("Kubernetes 1.37.1 verified")
        select("Rotate client credentials")
        confirm("Rotate client credentials")
        wait("Client credentials rotated")
        select("Add worker")
        confirm("Add worker")
        wait("Verified 1 worker")
        select("Cordon", "demo-w1")
        click("//button[contains(.,'Check maintenance readiness')]")
        confirm("Cordon node", "demo-w1")
        wait("demo-w1 · cordoned")
        select("Replace worker", "demo-w1")
        confirm("Replace worker", "DELETE demo-w1")
        wait("Verified 1 worker · Replace demo-w1 with demo-w2")
        assert "sensitive-value" not in browser.page_source
        browser.get(base + "/backups")
        click("//summary[contains(.,'Recover Kubernetes')]")
        click("//summary[contains(.,'machine-test')]")
        wait("SHA-256")
        assert element("//form[@action='/backups/etcd']//input[@name='__RequestVerificationToken']").get_attribute("value")
        element("//form[@action='/backups/etcd']//input[@name='password']").send_keys("incorrect")
        click("//button[contains(.,'Verify and download snapshot')]")
        wait("Check the local administrator password")
    except Exception:
        print(browser.execute_script("return document.body?.innerText")[:2500])
        raise
