"""Run only against a fresh Checks --browser --access instance."""
from datetime import datetime, timedelta, timezone
from pathlib import Path
import secrets
import sqlite3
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
label = "Reviewer authenticator"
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


def status(b, path):
    return b.execute_async_script("""
        const [path, done] = arguments;
        fetch(path, {redirect:'manual'}).then(r => done(r.status));
    """, path)


def expiry(b, days):
    value = (datetime.now(timezone.utc) + timedelta(days=days)).strftime("%Y-%m-%dT%H:%M")
    b.execute_script("arguments[0].value=arguments[1]", element(b, "input[name=expires-1]"), value)
    return value


with browser() as owner, browser() as user:
    try:
        user.execute_cdp_cmd("WebAuthn.enable", {})
        auth = user.execute_cdp_cmd("WebAuthn.addVirtualAuthenticator", {"options": {
            "protocol": "ctap2", "transport": "internal", "hasResidentKey": True,
            "hasUserVerification": True, "isUserVerified": True, "automaticPresenceSimulation": True
        }})
        owner.get(base + "/")
        element(owner, "#token").send_keys((root / "setup-token").read_text().strip())
        element(owner, "#password").send_keys(admin)
        element(owner, "#confirm").send_keys(admin)
        submit(owner, "/session")
        for days in [-1, 2]:
            owner.get(base + "/users")
            element(owner, 'a[href="/users?id=new"]').click()
            element(owner, "#username").send_keys("reviewer")
            element(owner, "#member-password").send_keys(password)
            element(owner, "#member-confirm").send_keys(password)
            element(owner, "details summary").click()
            element(owner, "input[name=grant-1][value=DownloadKubeconfig]").click()
            until = expiry(owner, days)
            element(owner, "#admin-password").send_keys(admin)
            submit(owner, "/security/accounts")
            wait(owner, "future UTC expiration" if days < 0 else "Account saved")
        wait(owner, "Expires " + until.replace("T", " "))
        print("PASS expired input rejected and future UTC grant persisted", flush=True)

        user.get(base)
        element(user, "#login-user").send_keys("reviewer")
        element(user, "#password").send_keys(password)
        submit(user, "/session")
        wait(user, "cluster-1")
        wait(user, "expires " + until.replace("T", " "))
        assert status(user, "/download/1/kubeconfig") == 200
        assert status(user, "/download/1/talosconfig") == 404
        assert status(user, "/users") == 403
        assert 'Talos dashboard' not in user.find_element("tag name", "body").text
        assert user.execute_async_script("""
            const done = arguments[0];
            fetch('/terminal/dashboard/1', {method:'POST'}).then(r=>done(r.status));
        """) == 403
        if element(user, "#menu-toggle").is_displayed():
            element(user, "#menu-toggle").click()
        element(user, '#navigation a[href="/my-security"]').click()
        wait(user, "No passkeys registered")
        element(user, "#passkey-name").send_keys(label)
        element(user, "#passkey-password").send_keys(admin)
        element(user, "#passkey-register").click()
        wait(user, "Verify your local password")
        element(user, "#passkey-password").send_keys(password)
        element(user, "#passkey-register").click()
        wait(user, "Remove " + label)
        assert len(user.execute_cdp_cmd("WebAuthn.getCredentials", auth)["credentials"]) == 1
        with sqlite3.connect(root / "manager.db") as db:
            payload = db.execute("SELECT Payload FROM MemberPasskeys").fetchone()[0]
            assert payload and label not in payload
            assert db.execute("SELECT SealedKeys FROM ManagerPasskeys").fetchone()[0] is None
        print("PASS member credential isolated, encrypted and protected by its own password", flush=True)

        # Simulate another browser retaining the original authenticated cookie.
        old_cookie = user.get_cookie("TalosManager")
        user.delete_all_cookies()
        user.get(base)
        element(user, "#passkey-login").click()
        wait(user, "cluster-1")
        assert status(user, "/security") == 403 and status(user, "/users") == 403
        assert status(user, "/download/2/kubeconfig") == 404
        user.get(base + "/my-security")
        submit(user, "/security/revoke-others")
        wait(user, "Other sessions signed out")
        current = user.get_cookie("TalosManager")
        user.delete_cookie("TalosManager")
        user.add_cookie(old_cookie)
        assert status(user, "/download/1/kubeconfig") in [0, 401]
        user.delete_cookie("TalosManager")
        user.add_cookie(current)
        assert status(user, "/download/1/kubeconfig") == 200
        print("PASS passkey retains member role and explicit revocation invalidates other sessions", flush=True)

        user.get(base)
        wait(user, "cluster-1")
        with sqlite3.connect(root / "manager.db") as db:
            db.execute("UPDATE Grants SET ExpiresUtc='2000-01-01 00:00:00'")
        assert status(user, "/download/1/kubeconfig") == 404
        wait(user, "No clusters assigned")
        print("PASS grant cutoff in an open circuit and direct download", flush=True)

        owner.refresh()
        wait(owner, "Expired 2000-01-01")
        element(owner, "#member-password").send_keys(admin)
        element(owner, "#member-confirm").send_keys(admin)
        element(owner, "#admin-password").send_keys(admin)
        submit(owner, "/security/accounts")
        wait(owner, "Account saved")
        assert status(user, "/my-security") in [0, 401]
        user.get(base)
        wait(user, "Sign in")
        assert not user.find_elements("id", "passkey-login")
        with sqlite3.connect(root / "manager.db") as db:
            assert db.execute("SELECT count(*) FROM MemberPasskeys").fetchone()[0] == 0
            events = " ".join(r[0] for r in db.execute("SELECT Action FROM AuditEvents"))
            assert "password reset" in events and "passkeys cleared" in events and "DownloadKubeconfig" in events
            assert all(secret not in events for secret in [admin, password, label])
        print("PASS admin reset revokes member sessions and passkeys, audit fields contain no secrets")
    except Exception:
        for b in [owner, user]:
            print(b.current_url, b.execute_script("return document.body?.innerText")[:850])
            b.save_screenshot(str(root / ("owner.png" if b == owner else "user.png")))
        raise
