"""Run against a fresh Checks --browser --maintenance instance only."""
import sys
import sqlite3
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
        browser.set_window_size(1320, 890)
        browser.get(base)
        element("//*[@id='password']").send_keys((root / "test-password").read_text())
        click("//form[@action='/session']/button[@type='submit']")
        wait("Kubernetes readiness")
        click("//summary[contains(.,'Alerts ·')]")
        click("//button[contains(.,'Configure alerts')]")
        # Exercise the editor without ever saving a destination or sending a webhook.
        auth = Select(element("//*[@id='alert-auth']"))
        assert auth.first_selected_option.get_attribute("value") == "None"
        test_hook = element("//button[normalize-space()='Test webhook']")
        assert not test_hook.is_enabled()
        for mode, label in [("Basic", "Username"), ("ApiKey", "API key"), ("Hmac", "HMAC signing secret"),
                            ("Bearer", "Bearer token")]:
            auth.select_by_value(mode)
            masked = element(f"//label[normalize-space()='{label}']/input[@type='password']")
            assert masked.get_attribute('value') == ""
            masked.send_keys("fixture-draft")
        auth.select_by_value("Headers")
        wait("Add header")
        for count in range(2, 5):
            click("//button[contains(.,'Add header')]")
            WebDriverWait(browser, 5).until(lambda b: len(b.find_elements("css selector", ".webhook-header")) == count)
        assert not element("//button[contains(.,'Add header')]").is_enabled()
        click("//button[normalize-space()='Remove']")
        WebDriverWait(browser, 5).until(lambda b: len(b.find_elements("css selector", ".webhook-header")) == 3)
        auth.select_by_value("MutualTls")
        wait("Client certificate")
        oversized = root / "oversized.pem"
        oversized.write_bytes(b"X" * 32769)
        element("//label[contains(.,'Client certificate')]/input[@type='file']").send_keys(str(oversized))
        wait("Unable to read the file")
        auth.select_by_value("Bearer")
        element("//label[normalize-space()='Bearer token']/input").send_keys("fixture-draft")
        Select(element("//*[@id='alert-format']")).select_by_value("Teams")
        wait("Choose authentication")
        assert not element("//button[contains(.,'Save alert rules')]").is_enabled()
        auth.select_by_value("Bearer")
        assert element("//label[normalize-space()='Bearer token']/input").get_attribute("value") == ""
        auth.select_by_value("None")
        wait("Adaptive Card")
        click("//button[contains(.,'Save alert rules')]")
        wait("Alert settings saved")
        click("//button[contains(.,'Configure alerts')]")
        assert Select(element("//*[@id='alert-format']")).first_selected_option.get_attribute("value") == "Teams"
        click("//fieldset[legend[contains(.,'Alert rules')]]//button[normalize-space()='Cancel']")
        click("//summary[contains(.,'Alerts ·')]")
        click("//nav[@class='ops-nav']/button[normalize-space()='Diagnostics']")
        wait("Download support bundle")
        response = browser.execute_async_script("""
            const done = arguments[0];
            fetch('/diagnostics/1').then(async r => done([r.status, r.headers.get("Content-Type"),
                Array.from(new Uint8Array(await r.arrayBuffer()).slice(0, 2))]));
        """)
        assert response == [200, 'application/zip', [80, 75]], response
        for width, theme in [(1320, "light"), (390, "dark")]:
            browser.set_window_size(width, 890)
            browser.execute_script("localStorage.setItem('talos.appearance', arguments[0])", theme)
            browser.refresh()
            wait("Kubernetes readiness")
            if element("//*[@id='menu-toggle']").is_displayed():
                click("//*[@id='menu-toggle']")
            click("//button[normalize-space()='Fleet health']")
            wait("v1.14.7 → v1.14.8")
            wait("1.37.0 → 1.37.1")
            Select(element("//select[option='Patch available']")).select_by_visible_text("Patch available")
            wait("1 of 1 cluster")
            assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
            browser.save_screenshot(str(root / ("fleet-" + theme + ".png")))
            click("//button[starts-with(@aria-label,'Inspect node versions')]")
            wait("Node versions")
            wait("Recorded plan")
            click("//button[contains(.,'passed ·')]")
            wait("Health history")
            wait("demo-cp1 · not ready")
            wait("etcd status unavailable")
            wait("Compare Kubernetes nodes")
            wait("kubectl get nodes -o wide")
            browser.execute_script("arguments[0].scrollIntoView({block:'center'})", element("//div[@class='check-report']"))
            assert browser.execute_script("return document.documentElement.scrollWidth <= innerWidth")
            browser.save_screenshot(str(root / ("fleet-detail-" + theme + ".png")))
            click("//summary[contains(.,'passed ·')]")
            wait("Hour (UTC)")
            click("//button[contains(@aria-label,'issues at')]")
            wait("Return to latest")
            click("//button[normalize-space()='Return to latest']")
            WebDriverWait(browser, 5).until(lambda b: b.execute_script(
                "return document.activeElement === document.querySelector('.check-report h3') && !document.body.innerText.includes('Return to latest')"))
            click("//button[normalize-space()='machine-test']")
            wait("Kubernetes readiness")
        with sqlite3.connect((root / "manager.db").as_uri() + "?mode=rw", uri=True) as db:
            db.executemany("""INSERT INTO Integrations(JobId, App, Version, Status, Message, Changed)
                              VALUES(1, ?, ?, ?, 'Synthetic fixture', unixepoch())""",
                           [("flux", "2.9.0", "Installed"), ("argo", "10.20.9", "Paused")])
        browser.set_window_size(1440, 1400)
        browser.get(base + "/updates")
        wait("Check GitHub releases")
        wait("Unchecked")
        wait("Installed tools")
        wait("Integration catalog")
        wait("Pinned version")
        wait("Catalog version")
        wait("Zero means no record here")
        assert "Approved" not in element("//*[@class='stack releases']").text
        wait("1 cluster")
        assert len(browser.find_elements("css selector", ".releases .badge[data-status=Ready]")) >= 5
        argo_path = "//tr[th/a[normalize-space()='Argo CD']]"
        assert "0 clusters" in element(argo_path).text
        click("//tr[th/a[normalize-space()='Flux CD']]//summary")
        wait("machine-test · 2.9.0")
        browser.execute_script("document.documentElement.style.colorScheme='light'")
        browser.save_screenshot(str(root / "updates.png"))
        browser.set_window_size(375, 840)
        browser.execute_script("document.documentElement.style.colorScheme='dark'")
        assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
        assert element("//section[@aria-labelledby='manager-version']//td[last()]").size["width"] > 240
        browser.save_screenshot(str(root / "updates-mobile.png"))
        browser.set_window_size(1440, 1400)
        if "--upstream" in sys.argv:
            click("//button[normalize-space()='Check GitHub releases']")
            WebDriverWait(browser, 60).until(lambda b: "Cached for 15 minutes" in b.find_element("tag name", "body").text)
            argo = element(argo_path)
            version = argo.find_elements("tag name", "td")[2].text
            assert version != "—"
            assert argo.find_element("tag name", "a").get_attribute("href") == (
                "https://github.com/argoproj/argo-helm/releases/tag/argo-cd-" + version)
            print("PASS direct Argo CD release link", version)
            print(browser.find_element("tag name", "table").text)
            assert "Matches pin" in element("//*[@class='stack releases']").text
            for name in ["kubectl", "helm", "litestream", "govc", "talosctl"]:
                row = element(f"//tr[th/a[normalize-space()='{name}']]")
                assert row.find_elements("tag name", "td")[2].text != "—", row.text
                print(row.text)
            browser.save_screenshot(str(root / "updates-checked.png"))
        browser.get(base + "/audit?jobId=1")
        wait("Issued support bundle")
        print("PASS support ZIP, recorded patch paths, responsive fleet history and audit link")
    except Exception:
        print(browser.execute_script("return document.body?.innerText")[:1300])
        raise
