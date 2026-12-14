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
        click("//summary[contains(.,'Alerts ·')]")
        click("//button[contains(.,'Configure alerts')]")
        Select(element("//*[@id='alert-format']")).select_by_value("Teams")
        wait("Adaptive Card")
        click("//button[contains(.,'Save alert rules')]")
        wait("Alert settings saved")
        click("//button[contains(.,'Configure alerts')]")
        assert Select(element("//*[@id='alert-format']")).first_selected_option.get_attribute("value") == "Teams"
        click("//fieldset[legend[contains(.,'Alert rules')]]//button[normalize-space()='Cancel']")
        click("//summary[contains(.,'Alerts ·')]")
        click("//summary[contains(.,'Diagnostics and audit')]")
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
            wait("Cluster maintenance")
            if element("//*[@id='menu-toggle']").is_displayed():
                click("//*[@id='menu-toggle']")
            click("//button[normalize-space()='Fleet health']")
            wait("v1.14.7 → v1.14.8")
            wait("1.37.0 → 1.37.1")
            Select(element("//select[option='Patch available']")).select_by_visible_text("Patch available")
            wait("1 of 1 cluster")
            assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
            browser.save_screenshot(str(root / ("fleet-" + theme + ".png")))
            click("//button[contains(.,'passed ·')]")
            wait("Health history")
            click("//summary[contains(.,'passed ·')]")
            wait("Hour (UTC)")
            click("//button[normalize-space()='machine-test']")
            wait("Cluster maintenance")
        browser.get(base + "/updates")
        wait("Check GitHub releases")
        wait("Unchecked")
        if "--upstream" in sys.argv:
            click("//button[normalize-space()='Check GitHub releases']")
            WebDriverWait(browser, 60).until(lambda b: "Cached for 15 minutes" in b.find_element("tag name", "body").text)
            print(browser.find_element("tag name", "table").text)
            assert "Same version" in browser.find_element("tag name", "table").text
        browser.get(base + "/audit?jobId=1")
        wait("Issued support bundle")
        print("PASS support ZIP, recorded patch paths, responsive fleet history and audit link")
    except Exception:
        print(browser.execute_script("return document.body?.innerText")[:1300])
        raise
