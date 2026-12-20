"""Run against a fresh Checks --browser --maintenance instance only."""
import sys
from pathlib import Path
from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.common.keys import Keys
from selenium.webdriver.support.ui import WebDriverWait, Select

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "test-password").is_file()
base = "http://127.0.0.1:5095"
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking", "--window-size=1440,1000",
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
        click("//button[normalize-space(.)='Diagnostics']")
        click("//*[@id='restore-inspection']/summary")
        click("//button[contains(.,'Compare VM inventory')]")
        wait("1 of 2 VM identities matched")
        wait("Hold changes.")
        click("//*[@id='restore-inspection']/summary")
        click("//button[@aria-label='Ask TCM']")
        element("//*[@id='ask-input']").send_keys("What does cordon mean?", Keys.ENTER)
        click("//*[@id='ask-panel']//button[normalize-space(.)='Open Maintenance']")
        wait("Cluster maintenance")
        assert "What does cordon mean?" in element("//*[@id='ask-panel']").text
        click("//button[@aria-label='Close assistant']")
        guidance = {
            "Cordon": "Running pods stay on the node.",
            "Drain": "DaemonSet pods stay.",
            "Uncordon": "Pending pods can start immediately.",
            "Reboot": "The previous scheduling state is restored",
            "Upgrade Kubernetes to 1.37.1": "Kubernetes patch offered by TCM from 1.37.0 to 1.37.1",
            "Rotate client credentials": "Old certificates remain valid until expiry.",
            "Add worker": "Increase capacity in one worker group",
            "Expand control plane to three": "etcd quorum",
            "Remove worker": "This permanently deletes the VM",
            "Replace worker": "A new VM of the same size and group must join before removal.",
        }

        def select(action, worker=None):
            Select(element("//label[contains(.,'Operation')]/select")).select_by_visible_text(action)
            wait(guidance[action])
            if worker:
                Select(element("//label[contains(text(),'Virtual machine')]/select")).select_by_value(worker)

        def confirm(action, name="machine-test"):
            wait("Type " + name + " to confirm")
            button = "//button[normalize-space(.)='" + action + "']"
            assert not element(button).is_enabled()
            click("//label[contains(.,'disruption risk')]/input")
            element("//input[@id='maintenance-confirm']").send_keys(name)
            WebDriverWait(browser, 5).until(lambda b: element(button).is_enabled())
            click(button)

        wait("When to use it")
        wait("What to watch for")
        wait("Afterward")
        select("Expand control plane to three")
        wait("Type EXPAND machine-test to confirm")
        wait("both must stay online")
        select("Drain", "demo-cp1")
        select("Uncordon", "demo-cp1")
        select("Reboot", "demo-cp1")
        wait("Restarting the only control plane interrupts API access.")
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
        click("//button[normalize-space(.)='Configure scale-out']")
        wait("1 → 2 workers")
        enable = "//button[normalize-space(.)='Enable scale-out']"
        assert not element(enable).is_enabled()
        element("//input[@id='auto-confirm']").send_keys("machine-test")
        WebDriverWait(browser, 5).until(lambda b: element(enable).is_enabled())
        click(enable)
        wait("Automatic scale-out enabled.")
        wait("Default workers · limit 2")
        click("//button[@aria-label='Disable scale-out for Default workers']")
        wait("Automatic scale-out disabled.")
        select("Cordon", "demo-w1")
        click("//button[contains(.,'Check maintenance readiness')]")
        confirm("Cordon node", "demo-w1")
        wait("demo-w1 · cordoned")
        select("Remove worker", "demo-w1")
        wait("Type DELETE demo-w1 to confirm")
        select("Replace worker", "demo-w1")
        confirm("Replace worker", "DELETE demo-w1")
        wait("Verified 1 worker · Replace demo-w1 with demo-w2")
        select("Add worker")
        Select(element("//*[@id='scale-group']")).select_by_value("+")
        wait("Create a named group")
        element("//label[contains(.,'Group name')]/input").send_keys("runner")
        element("//*[@id='scale-count']").send_keys("\ue013")
        wait("runner · 0 → 2 workers")
        wait("8 vCPU · 16 GiB RAM · 100 GiB disk · 2 DHCP leases")
        click("//button[normalize-space(.)='Override placement']")
        wait("Use cluster default")
        click("//button[@aria-label='About Node taints']")
        wait("A toleration grants permission")
        for theme, width in [("light", 1320), ("dark", 390)]:
            Select(element("//*[@id='appearance']")).select_by_value(theme)
            browser.set_window_size(width, 900)
            browser.execute_script("arguments[0].scrollIntoView({block:'center'})", element("//*[@id='scale-group']"))
            assert browser.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
            browser.save_screenshot(str(root / ("workers-" + theme + ".png")))
        browser.set_window_size(1320, 890)
        confirm("Add 2 workers")
        wait("Verified 3 workers")
        select("Remove worker", "demo-runner-w1")
        wait("runner · 2 → 1 workers")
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
