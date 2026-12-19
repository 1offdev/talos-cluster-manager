"""Run only against a fresh Checks --browser --accounts fixture."""
from pathlib import Path
import secrets
import sqlite3
import sys

from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support import expected_conditions as ec
from selenium.webdriver.support.ui import WebDriverWait

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
base = "http://localhost:5097"
admin = secrets.token_hex(16)
password = secrets.token_hex(16)
entra = "--entra" in sys.argv or "--wrong-tenant" in sys.argv
issuer = "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/v2.0" if entra else "https://identity.example.invalid"
subject = "entra-oid:22222222-2222-4222-8222-222222222222" if entra else "approved"


def browser():
    options = webdriver.ChromeOptions()
    options.binary_location = "/usr/bin/chromium"
    for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
                 "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"]:
        options.add_argument(flag)
    return webdriver.Chrome(options=options, service=Service("/usr/bin/chromedriver"))


def find(driver, selector):
    return WebDriverWait(driver, 8).until(lambda d: d.find_element("css selector", selector))


def wait(driver, text):
    WebDriverWait(driver, 12).until(lambda d: text in (d.execute_script("return document.body?.innerText") or ""))


def submit(driver, form):
    old = find(driver, "body")
    find(driver, f'form[action="{form}"] button[type=submit]').click()
    WebDriverWait(driver, 8).until(ec.staleness_of(old))


def check_credentials(local):
    with sqlite3.connect(root / "manager.db") as db:
        stored = db.execute("SELECT Hash, Issuer, Subject FROM Accounts WHERE Name='reviewer'").fetchone()
        assert stored is not None and stored[1:] == (issuer, subject)
        assert bool(stored[0]) == local
        if not local:
            assert db.execute("SELECT count(*) FROM MemberPasskeys").fetchone()[0] == 0


def save():
    find(owner, "#admin-password").send_keys(admin)
    submit(owner, "/security/accounts")
    wait(owner, "Account saved")


def try_password():
    member.get(base)
    find(member, "#login-user").send_keys("reviewer")
    find(member, "#password").send_keys(password)
    submit(member, "/session")


with browser() as owner, browser() as member:
    owner.get(base)
    find(owner, "#token").send_keys((root / "setup-token").read_text().strip())
    find(owner, "#password").send_keys(admin)
    find(owner, "#confirm").send_keys(admin)
    submit(owner, "/session")

    owner.get(base + "/users?id=new")
    find(owner, "#sso-link a").click()
    assert not owner.find_elements("id", "passkey-register")
    for field, value in [("issuer", issuer), ("client", "test"), ("secret", "wrong-tenant" if "--wrong-tenant" in sys.argv else "test"),
                         ("subject", "admin-only"), ("sso-password", admin)]:
        find(owner, "#" + field).send_keys(value)
    submit(owner, "/security/sso")
    wait(owner, "settings saved")
    member.get(base)
    submit(member, "/sso")
    wait(member, "SSO failed")
    with sqlite3.connect(root / "manager.db") as db:
        assert db.execute("SELECT count(*) FROM Accounts").fetchone()[0] == 0
    print("PASS valid provider identity with group claims refused before administrator approval", flush=True)
    find(owner, ".sso-links a.button").click()
    find(owner, "#username").send_keys("reviewer")
    choice = find(owner, "#sso-only")
    if not choice.is_selected():
        choice.click()
    assert not any(field.is_displayed() for field in owner.find_elements("id", "member-password"))
    assert find(owner, "#member-subject").get_property("required")
    find(owner, "#member-subject").send_keys("Approved" if "--case" in sys.argv else subject)
    find(owner, "details summary").click()
    find(owner, 'input[name=grant-1][value=View]').click()
    save()
    if "--case" in sys.argv or "--wrong-tenant" in sys.argv:
        submit(member, "/sso")
        wait(member, "SSO failed")
        print("PASS mismatched tenant or subject denied")
        sys.exit(0)
    assert find(owner, "#sso-only").is_selected()
    check_credentials(False)
    print("PASS provider setup from Users and SSO-only creation without a password", flush=True)

    try_password()
    wait(member, "Sign-in failed")
    submit(member, "/sso")
    wait(member, "cluster-1")
    assert "cluster-2" not in find(member, "body").text
    member.get(base + "/my-security")
    wait(member, "Active sessions")
    assert not member.find_elements("css selector", 'form[action="/security/password"], form[data-passkey]')
    # Submit directly with a valid session and token even though the UI hides the controls.
    assert member.execute_async_script("""
        const [pwd, done] = arguments;
        fetch('/passkeys/register/options', {
            method: 'POST', referrerPolicy: 'same-origin',
            body: new URLSearchParams({password:pwd, label:'test',
                __RequestVerificationToken:document.querySelector('[name=__RequestVerificationToken]').value})
        }).then(r => done(r.status))
    """, password) == 409
    for route in ["/vcenter-setup/run", "/security/directory/save", "/security/directory/search"]:
        assert member.execute_async_script("""
            const [route, done] = arguments;
            fetch(route, {method: "POST"}).then(r => done(r.status));
        """, route) == 403
    for route in ["/vcenter-setup", "/security/directory", "/users", "/security", "/sessions", "/logs"]:
        assert member.execute_async_script("""
            const [route, done] = arguments;
            fetch(route, {redirect: 'manual'}).then(r => done(r.status));
        """, route) == 403, route
    print("PASS SSO-only sign-in, member permissions and personal security restrictions", flush=True)

    find(owner, "#sso-only").click()
    assert find(owner, "#member-password").get_property("required")
    assert find(owner, "#member-confirm").get_property("required")
    find(owner, "#member-password").send_keys(password)
    find(owner, "#member-confirm").send_keys(password)
    save()
    check_credentials(True)
    assert not find(owner, "#sso-only").is_selected()
    try_password()
    wait(member, "cluster-1")
    member.get(base + "/my-security")
    find(member, 'form[action="/security/password"]')
    print("PASS enabling local sign-in requires a fresh password and restores personal controls", flush=True)

    find(owner, "#sso-only").click()
    save()
    check_credentials(False)
    try_password()
    wait(member, "Sign-in failed")
    print("PASS returning to SSO-only revokes the local session and removes its password", flush=True)
