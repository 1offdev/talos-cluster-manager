"""Use only with a fresh Checks --browser --oidc host."""
from pathlib import Path
import secrets
import sqlite3
import sys
from selenium import webdriver
from selenium.webdriver.support.ui import WebDriverWait, Select
from sso_provider import provider

root = Path(sys.argv[1])
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
base = "http://127.0.0.1:5098"
password = secrets.token_hex(16)
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for arg in ["--headless", "--no-sandbox", "--window-size=1440,1100", "--disable-dev-shm-usage"]:
    options.add_argument(arg)
with provider(root) as (url, ca, observed), webdriver.Chrome(
        options=options, service=webdriver.ChromeService("/usr/bin/chromedriver")) as browser:
    def find(selector):
        return WebDriverWait(browser, 6).until(lambda b: b.find_element("css selector", selector))

    def wait(message):
        WebDriverWait(browser, 8).until(lambda b: message in b.find_element("tag name", "body").text)

    def fill(selector, value):
        find(selector).clear()
        find(selector).send_keys(value)

    browser.get(base + "/security")
    fill("#token", (root / "setup-token").read_text().strip())
    fill("#password", password)
    fill("#confirm", password)
    find("form[action='/session'] button[type=submit]").click()
    wait("vCenter")
    browser.get(base + "/security")
    for key, value in [("issuer", url + "/realms/example"), ("client", "signin"), ("secret", "signin-fixture"),
                       ("sso-password", password)]:
        fill("#" + key, value)
    browser.execute_script("arguments[0].value = arguments[1]", find("#sso-ca"), ca)
    find("button[value=save]").click()
    wait("settings saved")
    for connector in ["keycloak", "scim"]:
        browser.get(base + "/security/directory")
        Select(find("#directory-kind")).select_by_value(connector)
        if connector == "keycloak":
            fill("#directory-client", "directory")
        else:
            fill("#directory-url", url + "/scim/v2")
            Select(find("#directory-mapping")).select_by_value("externalId")
        if "--inspect" in sys.argv:
            browser.save_screenshot("/tmp/" + connector + "-setup.png")
        fill("#directory-secret", "directory-fixture")
        find("input[name=confirmed]").click()
        fill("#directory-password", password)
        find("button[value=save]").click()
        wait("Directory search enabled")
        assert find("#directory-secret").get_property("value") == ""
        browser.get(base + "/users")
        find("a[href$='#discover']").click()
        wait("Selecting a person")
        assert browser.execute_async_script("""
            const done = arguments[0];
            fetch('/security/directory/search', {method:'POST', body:new URLSearchParams({term:'test'})})
              .then(r=>done(r.status));
        """) == 400
        Select(find("#directory-search select")).select_by_value("email")
        fill("#directory-search input[name=term]", "example@")
        find("#directory-search button[type=submit]").click()
        wait("Matches found")
        assert not find(".directory-results li:last-child button").is_enabled()
        assert not browser.find_elements("css selector", ".directory-results b")
        if connector == "scim":
            wait("Already linked")
            assert not find(".directory-results li:first-child button").is_enabled()
            assert any("emails.value" in path for path in observed)
            browser.set_window_size(390, 844)
            assert browser.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
            browser.set_window_size(1440, 1100)
            break
        assert any("email=example%40" in path for path in observed)
        if "--inspect" in sys.argv:
            browser.save_screenshot("/tmp/dir-preview.png")
        find(".directory-results li:first-child button").click()
        assert find("#username").get_property("value") == "example"
        assert find("#member-subject").get_property("value") == "fixture-user"
        assert find("#sso-only").is_selected() and not find("input[name=cluster-admin]").is_selected()
        with sqlite3.connect(root / "manager.db") as db:
            assert db.execute("select count(*) from Accounts").fetchone()[0] == 0
            assert "directory-fixture" not in db.execute("select Protected from Sso").fetchone()[0]
        fill("#admin-password", password)
        find("form[action='/security/accounts'] button[type=submit]").click()
        wait("Account saved")
        with sqlite3.connect(root / "manager.db") as db:
            assert db.execute("select Name, Subject, Hash from Accounts").fetchall() == [("example", "fixture-user", "")]
    browser.get(base + "/security/directory")
    fill("#directory-password", password)
    find("button[value=disable]").click()
    wait("Directory search disabled")
    logs = (root / "logs" / "manager.jsonl").read_text()
    assert all(s not in logs for s in ["example@", "directory-fixture", "lookup-fixture", "fixture-user"])
    print("PASS Keycloak and SCIM search, CSRF, explicit SSO-only approval, encrypted storage, disabled and linked results, redaction")
