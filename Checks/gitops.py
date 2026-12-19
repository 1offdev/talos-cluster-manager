"""Run against a fresh Checks --browser --maintenance instance only."""
import sqlite3
import json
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

    def snapshot(name):
        assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
        browser.save_screenshot(str(root / ("gitops-" + name + ".png")))

    browser.get(base)
    element("//*[@id='password']").send_keys((root / "test-password").read_text())
    click("//form[@action='/session']/button[@type='submit']")
    wait("Kubernetes readiness")
    with sqlite3.connect((root / "manager.db").as_uri() + "?mode=rw", uri=True) as db:
        assert db.execute("SELECT Id, Name FROM Jobs").fetchall() == [(1, "machine-test")]
        db.executemany("""INSERT INTO Integrations(JobId, App, Version, Status, Message, Changed)
                          VALUES(1, ?, ?, ?, 'Synthetic fixture', unixepoch())""",
                       [("flux", "2.10.2", "Installed"), ("flux-sync", "1", "Paused")])

    browser.set_window_size(1370, 1000)
    click("//button[normalize-space()='GitOps']")
    wait("Review installation")
    wait("Paused")
    snapshot("desktop")
    Select(element("//*[@id='gitops-cluster']")).select_by_value("1")
    Select(element("//*[@id='gitops-controller']")).select_by_value("argo")
    click("//label[contains(., 'Needs attention')]/input")
    wait("No controllers match")
    click("//button[normalize-space()='Clear filters']")
    click("//tr[@data-controller='argo']//button")
    wait("Review Argo CD")
    install = element("//button[normalize-space()='Install integration']")
    assert not install.is_enabled()
    browser.execute_cdp_cmd("Browser.grantPermissions", {"origin": base, "permissions": ["clipboardReadWrite", "clipboardSanitizedWrite"]})

    def confirm_name(field, action):
        target = element(f"//*[@id='{field}']")
        click(f"//div[label[@for='{field}']]/button[@aria-label='Copy cluster name']")
        wait("Copied")
        assert not action.is_enabled() and target.get_attribute("value") == ""
        target.send_keys(Keys.CONTROL, "v")
        assert target.get_attribute("value") == "machine-test"
        WebDriverWait(browser, 5).until(lambda b: action.is_enabled())

    confirm_name("integration-confirm", install)
    snapshot("confirmation")
    click("//summary[contains(.,'Inspect with the CLI')]")
    wait("kubectl -n argocd get applications.argoproj.io machine-test-bootstrap")
    assert element("//a[contains(.,'Open terminal for machine-test')]").get_attribute("href") == base + "/terminal?cluster=1"
    snapshot("review")
    click("//button[normalize-space()='Cancel']")
    wait("Controllers and repository sync")
    browser.set_window_size(390, 912)
    snapshot("mobile")
    click("//tr[@data-controller='flux']//button")
    wait("A previous sync paused")
    click("//button[normalize-space()='Review first sync']")
    wait("Enter a canonical HTTPS")
    element("//label[contains(.,'HTTPS clone URL')]/input").send_keys("https://git.example.org/team/demo.git")
    click("//summary[contains(.,'Private repository')]")
    element("//label[contains(.,'Git username')]/input").send_keys("synthetic-user")
    element("//label[contains(.,'Read-only token')]/input").send_keys("synthetic-value")
    click("//button[normalize-space()='Review first sync']")
    wait("Preview Kubernetes resources")
    click("//summary[contains(.,'Preview Kubernetes resources')]")
    wait("Credentials are excluded")
    manifest = element("//pre[@aria-label='GitOps resources']/code").text
    assert "synthetic-value" not in manifest and "synthetic-user" not in manifest
    assert [item["kind"] for item in json.loads(manifest)["items"]] == ["GitRepository", "Kustomization"]
    snapshot("preview")
    sync = element("//button[normalize-space()='Start GitOps sync']")
    confirm_name("sync-confirm", sync)
    snapshot("sync-confirmation")
    click("//button[normalize-space()='Back']")
    click("//button[normalize-space()='Clear form']")
    WebDriverWait(browser, 5).until(lambda b: element("//label[contains(.,'Read-only token')]/input").get_attribute("value") == "")
    click("//button[normalize-space()='All controllers']")
    wait("Controllers and repository sync")
    print("PASS GitOps filtering, controller review, CLI handoff and redacted bootstrap preview")

    # Hold a simulated operation in progress without running an installer.
    with sqlite3.connect((root / "manager.db").as_uri() + "?mode=rw", uri=True) as db:
        db.execute("UPDATE Integrations SET Status='Running' WHERE JobId=1 AND App='flux-sync'")
    toggle = "//button[@popovertarget='active-work']"
    click(toggle)
    wait("Flux CD repository sync setup")
    snapshot("activity-mobile")
    browser.set_window_size(1370, 1000)
    browser.get(base + "/logs")
    click(toggle)
    wait("machine-test · Running")
    snapshot("activity-desktop")
    browser.get(base)
    click("//form[@action='/logout']/button")
    element("//*[@id='password']").send_keys((root / "test-password").read_text())
    click("//form[@action='/session']/button[@type='submit']")
    click(toggle)
    click("//*[@id='active-work']/a")
    wait("Cluster integrations")
    wait("Work continues if you leave")
    snapshot("activity-return")
    with sqlite3.connect((root / "manager.db").as_uri() + "?mode=rw", uri=True) as db:
        db.execute("UPDATE Integrations SET Status='Paused' WHERE JobId=1 AND App='flux-sync'")
    WebDriverWait(browser, 10).until(lambda b: not b.find_elements("css selector", ".work-status, .activity-toggle"))
    print("PASS activity across pages, sign-out, sign-in, direct navigation and pause")

    # Historical download errors included a misleading partial installation warning.
    with sqlite3.connect((root / "manager.db").as_uri() + "?mode=rw", uri=True) as db:
        db.execute("DELETE FROM Integrations WHERE JobId=1 AND App='flux-sync'")
        db.execute("""UPDATE Integrations SET Status='Paused', Message=? WHERE JobId=1 AND App='flux'""",
                   ("Cannot download the pinned GitHub release. Check network access. Inspect the release and any remaining resources before retrying. Reference abc123.",))
    browser.get(base)
    click("//button[normalize-space()='GitOps']")
    click("//tr[@data-controller='flux']//button")
    wait("The last download failed before this attempt changed the cluster")
    review = element("//section[contains(@class,'gitops-controller')]").text
    assert "Reference abc123" in review and "earlier partial installation" not in review and "remaining resources" not in review
    snapshot("download-failure")
