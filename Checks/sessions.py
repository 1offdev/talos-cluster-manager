"""Run only against a fresh Checks --browser --access instance."""
from pathlib import Path
import secrets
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


def rotate(b, old, new):
    element(b, "form[action='/security/password']").find_element("xpath", "../summary").click()
    for name, value in [("current", old), ("replacement", new), ("repeat", new)]:
        element(b, f'input[name="{name}"]').send_keys(value)
    submit(b, "/security/password")


with browser() as owner, browser() as user:
    owner.get(base)
    element(owner, "#token").send_keys((root / "setup-token").read_text().strip())
    element(owner, "#password").send_keys(admin)
    element(owner, "#confirm").send_keys(admin)
    submit(owner, "/session")
    owner.get(base + "/users")
    element(owner, 'a[href="/users?id=new"]').click()
    element(owner, "#username").send_keys("reviewer")
    element(owner, "#member-password").send_keys(password)
    element(owner, "#member-confirm").send_keys(password)
    element(owner, "#admin-password").send_keys(admin)
    submit(owner, "/security/accounts")
    wait(owner, "Account saved")
    signin(user, "reviewer", password)
    user.get(base + "/my-security")
    wait(user, "Active sessions")
    assert not user.find_elements("name", "reference")
    owner.get(base + "/my-security")
    assert "reviewer · password" not in element(owner, "main").text
    owner.get(base + "/users")
    element(owner, 'main a[href="/sessions"]').click()
    wait(owner, "reviewer · password")
    submit(owner, "/security/revoke-session")
    wait(owner, "Selected session ended")
    user.get(base)
    wait(user, "Sign in")
    print("PASS member session isolation and targeted administrator revocation", flush=True)
    signin(user, "reviewer", password)
    for browser_instance, page, name, old in [(user, "/my-security", "reviewer", password), (owner, "/my-security", "", admin)]:
        new = secrets.token_hex(16)
        browser_instance.get(base + page)
        rotate(browser_instance, secrets.token_hex(16), new)
        wait(browser_instance, "Check your current password")
        browser_instance.get(base + page)
        stale = browser_instance.get_cookie("TalosManager")
        rotate(browser_instance, old, new)
        wait(browser_instance, "Local password changed")
        browser_instance.add_cookie(stale)
        browser_instance.get(base)
        wait(browser_instance, "Sign in")
        browser_instance.delete_all_cookies()
        signin(browser_instance, name, old)
        wait(browser_instance, "Sign-in failed")
        signin(browser_instance, name, new)
        wait(browser_instance, "Sign out")
    owner.get(base + "/audit?category=Access")
    wait(owner, "Changed own local password")
    assert all(value not in owner.page_source for value in [password, admin, new])
    print("PASS password checks, old session and password blocked, new login and redacted audit")
